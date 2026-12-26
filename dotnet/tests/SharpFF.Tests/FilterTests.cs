using System.Collections.Concurrent;
using SharpFF.Filter;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Every line of the lists is a filter graph (or complete output options when it starts with '-') compared byte for byte with the reference.</summary>
public class FilterTests
{
    internal const string Exact = "-sws_flags +accurate_rnd+bitexact ";
    internal static string Video => Media("filter_420.y4m", "-f lavfi -i testsrc2=s=160x120:r=10:d=1.2,format=yuv420p -strict -1");
    /// <summary>Odd size, no subsampling.</summary>
    internal static string Odd => Media("filter_444.y4m", "-f lavfi -i testsrc=s=101x57:r=10:d=0.7,format=yuv444p -strict -1");
    internal static string Stereo => Media("filter_s16.wav", "-f lavfi -i aevalsrc=exprs='0.45*sin(440*2*PI*t)+0.4*random(0)|0.8*sin(3000*t)':s=44100:d=0.7 -c:a pcm_s16le");
    internal static string Surround => Media("filter_f32.wav", "-f lavfi -i aevalsrc=exprs='0.7*sin(500*t)|0.4*sin(3000*t)|0.2*sin(900*t)|0.9*sin(60*t)|0.3*sin(700*t)|0.5*sin(4000*t)':c=5.1:s=48000:d=0.5 -c:a pcm_f32le");
    internal static string Mono32 => Media("filter_s32.wav", "-f lavfi -i aevalsrc=exprs='1.2*sin(500*t)':s=8000:d=0.8 -c:a pcm_s32le");

    /// <summary>Compares all lines and reports every one that differs.</summary>
    internal static void Run(string lines, Action<string> compare)
    {
        var bad = new ConcurrentBag<string>();
        Parallel.ForEach(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries), new ParallelOptions { MaxDegreeOfParallelism = 3 }, l =>
        {
            try { compare(l); }
            catch (Exception e) { bad.Add($"{l}: {e.Message}"); }
        });
        Assert.True(bad.IsEmpty, string.Join("\n", bad.Take(20)));
    }

    internal static void Same(string file, string line) => AssertSame(file, Exact + (line[0] == '-' ? line : "-vf " + line) + (line.Contains("yuv4mpegpipe") ? "" : " -f framecrc"));

    [Fact]
    public void Basic() => Run(BasicList, static l => Same(Video, l));

    [Fact]
    public void BasicOddSize() => Run(BasicList, static l =>
    {
        if (!NotForOddSize.Contains(l)) Same(Odd, l);
    });

    private const string BasicList = """
        null
        crop=80:60
        crop=81:61:3:5
        crop=81:61:3:5:exact=1
        crop=iw/2:ih/2:n*3:mod(n*5\,60)
        crop=w=in_h:h=ih:x=t*20:keep_aspect=1
        hflip
        vflip
        hflip,vflip
        transpose
        transpose=1
        transpose=cclock
        transpose=dir=clock_flip
        transpose=1:portrait
        transpose=1:landscape
        pad=200:180:20:30
        pad=200:180:-1:-1:red
        pad=w=iw+31:h=ih+17:x=(ow-iw)/2:y=(oh-ih)/2:color=0x336699
        pad=aspect=16/9:color=blue@0.5
        pad=ih*16/9:ih:x=-1
        fps=25
        fps=5
        fps=30000/1001:round=up
        fps=3:round=down
        fps=ntsc:eof_action=pass
        fps=7:start_time=0.5
        fps=source_fps/3
        setpts=2*PTS
        setpts=PTS-STARTPTS+3/TB
        setpts=N/(25*TB)
        settb=1/1000
        settb=AVTB,setpts=PTS+100
        trim=0.5:1.2
        trim=start_frame=3:end_frame=7
        trim=start=0.3:duration=0.5,setpts=PTS-STARTPTS
        trim=start_pts=4:end_pts=8
        select=not(mod(n\,3))
        select='between(t,0.3,0.9)'
        select='gt(scene,0.01)'
        select='eq(prev_selected_n,n-1)+isnan(prev_selected_n)'
        select=0
        scale=80:60:flags=bicubic+accurate_rnd+bitexact
        scale=80:-1:flags=bicubic+accurate_rnd+bitexact
        scale=-2:70:flags=bicubic+accurate_rnd+bitexact
        scale=iw*2:ih/2:flags=bicubic+accurate_rnd+bitexact
        scale=320x200:flags=bicubic+accurate_rnd+bitexact
        scale=qcif:flags=bicubic+accurate_rnd+bitexact
        scale=w=200:h=200:force_original_aspect_ratio=decrease:flags=bicubic+accurate_rnd+bitexact
        scale=w=200:h=200:force_original_aspect_ratio=increase:force_divisible_by=16:flags=bicubic+accurate_rnd+bitexact
        scale=200:100:reset_sar=1:flags=bicubic+accurate_rnd+bitexact
        scale=out_range=full:flags=bicubic+accurate_rnd+bitexact
        scale=in_range=full:out_range=tv:flags=bicubic+accurate_rnd+bitexact
        scale=out_color_matrix=bt709:flags=bicubic+accurate_rnd+bitexact,format=rgb24
        scale=80:60:flags=bicubic+accurate_rnd+bitexact,format=rgb24
        format=rgb24
        format=gray
        format=pix_fmts=rgb24|yuv422p|yuv444p10
        format=pal8
        -pix_fmt yuv444p10le
        -s 90x44 -pix_fmt bgra
        -s 90x44 -vf hflip -sws_flags bilinear+accurate_rnd+bitexact
        sws_flags=lanczos+accurate_rnd+bitexact;scale=70:70
        format=rgba,hflip,transpose=1
        format=rgb48le,hflip,transpose=2,crop=33:44
        format=yuv422p10le,hflip,vflip,pad=300:200:10:10:green
        format=gbrp,transpose=3,hflip
        format=nv12,hflip,transpose=1,vflip
        format=yuyv422,hflip,vflip
        hflip=enable='between(n,3,6)'
        [in]crop=100:100[a];[a]hflip[out]
        -frames:v 3 -vf fps=20
        -f yuv4mpegpipe
        -pix_fmt yuv444p -f yuv4mpegpipe
        -pix_fmt yuv420p10le -strict -1 -f yuv4mpegpipe
        -pix_fmt gray -strict -1 -f yuv4mpegpipe
        -pix_fmt yuv411p -f yuv4mpegpipe
        -pix_fmt yuv422p16le -strict -1 -f yuv4mpegpipe
        -vf fps=30000/1001 -f yuv4mpegpipe
        """;

    [Fact]
    public void OverlayFadeDraw() => Run(OverlayFadeDrawList, static l => Same(Video, l));

    [Fact]
    public void OverlayFadeDrawOddSize() => Run(OverlayFadeDrawList, static l =>
    {
        if (!NotForOddSize.Contains(l)) Same(Odd, l);
    });

    private const string OverlayFadeDrawList = """
        split[a][b];[b]scale=60:40,format=yuva420p[c];[a][c]overlay=10:20
        split[a][b];[b]scale=61:41[c];[a][c]overlay=x=-7:y=-9
        split[a][b];[b]scale=61:41,format=yuva420p,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30
        split[a][b];[b]scale=80:41,format=yuva422p,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv422
        split[a][b];[b]scale=81:41,format=yuva444p,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv444
        split[a][b];[b]scale=81:41,format=yuva420p10le,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv420p10
        split[a][b];[b]scale=81:41,format=yuva422p10le,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv422p10
        split[a][b];[b]scale=81:41,format=yuva444p10le,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv444p10
        split[a][b];[b]scale=81:41,format=rgba,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=rgb
        split[a][b];[b]scale=81:41,format=gbrap,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=gbrp
        split[a][b];[b]scale=81:41,format=rgba,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=auto
        format=yuva420p,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9
        format=nv12,split[a][b];[b]scale=81:41,format=yuva420p,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9
        format=yuva444p10le,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9:format=yuv444p10
        format=rgba,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9:format=rgb,format=rgba
        split[a][b];[b]trim=end_frame=5[c];[a][c]overlay=x=20:y=9:eof_action=pass
        split[a][b];[b]trim=end_frame=5[c];[a][c]overlay=x=20:y=9:eof_action=endall
        split[a][b];[b]trim=end_frame=5[c];[a][c]overlay=x=20:y=9:shortest=1
        split[a][b];[b]trim=end_frame=5[c];[a][c]overlay=x=20:y=9:repeatlast=0
        split[a][b];[b]trim=start_frame=5[c];[a][c]overlay=x=20:y=9
        split[a][b];[b]fps=3[c];[a][c]overlay=x=20:y=9
        split[a][b];[b]fps=3[c];[a][c]overlay=x=20:y=9:ts_sync_mode=nearest
        split[a][b];[b]fps=30[c];[a][c]overlay=x=20:y=9
        split[a][b];[a]fps=30[c];[c][b]overlay=x=20:y=9
        split[a][b];[a][b]overlay=x=20:y=9:enable='between(n,3,7)'
        split[a][b];[a][b]overlay=x=20:y=9:eval=init
        fade=in:0:10
        fade=out:3:10
        fade=t=in:st=0.3:d=0.8
        fade=t=out:st=0.3:d=0.8
        fade=t=out:st=0.3:d=0.8:color=red
        format=gbrp,fade=t=out:st=0.3:d=0.8:color=red
        format=gbrp,fade=t=out:st=0.3:d=0.8
        format=rgb24,fade=t=out:st=0.3:d=0.8
        format=yuv420p10le,fade=t=out:st=0.3:d=0.8
        format=yuv422p16le,fade=t=out:st=0.3:d=0.8
        format=yuvj420p,fade=t=out:st=0.3:d=0.8
        format=yuv440p,fade=in:2:5
        format=yuva420p,fade=in:2:5
        drawbox
        drawbox=10:10:30:30:red
        drawbox=10:10:31:33:red@0.5:t=5
        drawbox=-3:-10:31:33:green@0.3:t=fill
        drawbox=x=iw/4:y=ih/4:w=iw/2:h=ih/2:c=invert:t=6
        format=rgb24,drawbox=10:10:31:33:blue@0.5:t=5
        format=yuva420p,drawbox=10:10:31:33:blue@0.5:t=5:replace=1,format=rgba
        format=yuv411p,drawbox=9:10:31:33:blue@0.5:t=15
        drawgrid=w=20:h=15:t=2:c=red@0.5
        drawgrid=x=5:y=3:w=iw/3:h=ih/3:t=2:c=invert
        format=bgra,drawgrid=x=5:y=3:w=iw/3:h=ih/3:t=1:c=white
        drawbox=10:10:30:30:red:enable='lt(t,0.5)'
        """;

    [Fact]
    public void EqHueLut() => Run(EqHueLutList, static l => Same(Video, l));

    [Fact]
    public void EqHueLutOddSize() => Run(EqHueLutList, static l =>
    {
        if (!NotForOddSize.Contains(l)) Same(Odd, l);
    });

    private const string EqHueLutList = """
        eq
        eq=contrast=1.5
        eq=contrast=-1.5:brightness=0.2
        eq=contrast=8:brightness=-0.3
        eq=contrast=7.8:brightness=-0.3
        eq=gamma=1.7
        eq=gamma=0.6:gamma_r=1.3:gamma_b=0.7:gamma_weight=0.4:contrast=1.2
        eq=saturation=2.5
        eq=saturation=0
        eq=eval=frame:contrast=1+n/10:brightness=sin(t):saturation=2-t
        format=gray,eq=contrast=2
        format=yuva422p,eq=contrast=0.7:brightness=0.1
        eq=contrast=2:enable='gt(n,4)'
        hue=h=90
        hue=H=1
        hue=s=0
        hue=s=-5:b=3
        hue=s=12
        hue=b=-2
        hue=H=2*PI*t:s=sin(2*PI*t)+1
        format=yuv422p10le,hue=h=33:s=1.5:b=1
        format=yuva420p10le,hue=h=133:s=9:b=-1
        format=yuva444p,hue=h=n*10
        format=yuv410p,hue=h=n*10:b=t
        lut
        lut=c0=negval:c1=negval
        lutyuv=y=negval
        lutyuv=y=gammaval(0.5):u=128
        lutyuv=y=gammaval709(1.5):v=val+20
        lutrgb=r=negval
        lutrgb=r=2*val:g=val/2:b=clipval
        format=rgba,lutrgb=r=2*val:g=val/2:a=val/3
        format=abgr,lutrgb=r=2*val:g=val/2:a=val/3
        format=gbrp10le,lutrgb=r=2*val:g=val/2
        format=gbrap,lut=c0=2*val:c1=val/2:c3=val/2
        format=rgb48le,lutrgb=r=2*val:g=val/2
        format=rgba64le,lutrgb=b=2*val:a=negval
        format=yuv420p10le,lutyuv=y=gammaval(0.7):u=negval
        format=gray12le,lut=c0=negval
        format=yuvj420p,lutyuv=y=negval
        format=yuv420p,lutyuv=y=if(gt(val\,100)\,w\,h)
        """;

    [Fact]
    public void Blur() => Run(BlurList, static l => Same(Video, l));

    [Fact]
    public void BlurOddSize() => Run(BlurList, static l =>
    {
        if (!NotForOddSize.Contains(l)) Same(Odd, l);
    });

    private const string BlurList = """
        boxblur
        boxblur=5
        boxblur=5:1
        boxblur=5:3
        boxblur=5:4:2:1
        boxblur=0:4:2:1
        boxblur=lr=7:lp=0:cr=2:cp=3
        boxblur=lr=min(w\,h)/6:lp=1:cr=hsub
        format=yuva420p,boxblur=5:2:3:2:4:3
        format=yuv420p10le,boxblur=5:3
        format=gbrp,boxblur=9:3
        format=gray,boxblur=9:3
        format=gray16le,boxblur=9:3
        format=yuv444p16le,boxblur=9:2:12:1
        gblur
        gblur=sigma=5
        gblur=sigma=20:steps=3
        gblur=sigma=2:steps=6:sigmaV=7
        gblur=sigma=2:planes=5
        gblur=sigma=0
        format=yuv422p10le,gblur=sigma=3:steps=2
        format=gbrp16le,gblur=sigma=3:steps=2
        format=gray,gblur=sigma=300:steps=2
        unsharp
        unsharp=3:3:2
        unsharp=7:5:-1.5:3:9:3
        unsharp=13:13:5
        unsharp=luma_msize_x=7:luma_msize_y=7:luma_amount=2.5
        unsharp=3:23:1
        unsharp=23:3:1
        format=yuva420p,unsharp=aa=2:ax=3
        format=yuv420p10le,unsharp=5:5:3:5:5:-2
        format=yuv444p12le,unsharp=5:5:5:7:7:-2
        format=yuv422p16le,unsharp=5:5:5:7:7:-2
        format=yuv422p16le,unsharp=13:13:5:11:11:-2
        """;

    [Fact]
    public void Deinterlace() => Run(DeinterlaceList, static l => Same(Video, l));

    [Fact]
    public void DeinterlaceOddSize() => Run(DeinterlaceList, static l =>
    {
        if (!NotForOddSize.Contains(l)) Same(Odd, l);
    });

    private const string DeinterlaceList = """
        yadif
        yadif=0
        yadif=1
        yadif=0:0
        yadif=1:1
        yadif=0:1:1
        format=yuv422p10le,yadif=1
        format=yuv444p16le,yadif=1
        format=gbrp12le,yadif=1
        format=gray16le,yadif=1
        format=yuva420p,yadif=1
        format=gray,yadif=1
        yadif=1:enable='between(n,3,6)'
        trim=end_frame=1,yadif=1
        trim=end_frame=2,yadif=1
        yadif=0,setpts=N/TB/7
        scale=9:9,yadif=1:0
        scale=35:8,yadif=1:0
        bwdif
        bwdif=0
        bwdif=1
        bwdif=0:0
        bwdif=1:1
        bwdif=0:1:1
        format=yuv422p10le,bwdif=1
        format=yuv444p16le,bwdif=1
        format=gbrp12le,bwdif=1
        format=gray16le,bwdif=1
        format=yuv420p14le,bwdif=1
        format=yuva420p,bwdif=1
        format=gray,bwdif=1
        bwdif=1:enable='between(n,3,6)'
        trim=end_frame=1,bwdif=1
        trim=end_frame=2,bwdif=1
        bwdif=0,setpts=N/TB/7
        scale=9:9,bwdif=1:0
        scale=35:8,bwdif=1:0
        yadif=2
        yadif=3
        scale=3:3,yadif=1
        scale=5:4,yadif=1
        """;

    /// <summary>Crops larger than the picture; overlays on odd sizes with alpha, where C reads the main alpha plane beyond the picture.</summary>
    private static readonly string[] NotForOddSize = [.. """
        crop=80:60
        crop=81:61:3:5
        crop=81:61:3:5:exact=1
        [in]crop=100:100[a];[a]hflip[out]
        format=yuva420p,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9
        format=yuva444p10le,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9:format=yuv444p10
        format=rgba,fade=out:0:12:alpha=1,split[a][b];[b]scale=81:41,fade=in:0:15:alpha=1[c];[a][c]overlay=x=7:y=9:format=rgb,format=rgba
        split[a][b];[b]scale=80:41,format=yuva422p,fade=in:0:15:alpha=1[c];[a][c]overlay=x=-7+n*5:y=-9+t*30:format=yuv422
        """.Split('\n')];

    [Fact]
    public void Audio() => Run(AudioList, static l =>
    {
        foreach (var f in (string[])[Stereo, Surround, Mono32]) AssertSame(f, $"-af {l} -c:a pcm_f64le -f framecrc");
    });

    [Fact]
    public void AudioMix() => Run(MixList, static l =>
    {
        foreach (var f in (string[])[Stereo, Surround, Mono32]) AssertSame(f, $"-af {l} -c:a pcm_f64le -enc_time_base filter -f framecrc");
    });

    private const string AudioList = """
        anull
        acopy
        aformat=s16p
        aformat=sample_fmts=fltp:sample_rates=22050:channel_layouts=mono
        aformat=f=u8
        aformat=channel_layouts=5.1|stereo
        aresample=8000
        aresample=48000:osf=s32
        atrim=0.2:0.5
        atrim=start=0.1:duration=0.2
        atrim=start_sample=100:end_sample=3000
        atrim=end=0.4,asetpts=PTS-STARTPTS+0.5/TB
        asetpts=N/SR/TB
        asetpts=PTS+S
        asettb=1/1000
        asettb=AVTB
        aselect='not(mod(n,2))'
        aselect='gt(t,0.2)',asetpts=N
        asplit[a][b];[b]anullsink;[a]anull
        volume=0.5
        volume=2
        volume=-6dB
        volume=6dB:precision=fixed
        volume=0.3:precision=fixed
        volume=130:precision=fixed
        volume=300:precision=fixed
        volume=0:precision=fixed
        volume=-1:precision=fixed
        volume=-1
        volume=0.7:precision=double
        aformat=s16p,volume=0.77:precision=fixed
        aformat=u8,volume=1.77:precision=fixed
        aformat=u8p,volume=1.77:precision=fixed
        aformat=s32,volume=0.77:precision=fixed
        aformat=s32p,volume=3.3:precision=fixed
        aformat=dbl,volume=3.3:precision=double
        aformat=dblp,volume=3.3:precision=double
        aformat=fltp,volume=3.3
        volume='t/2':eval=frame
        volume='if(lt(t,0.3),1,max(1-(t-0.3)/0.5,0))':eval=frame
        volume='0.1*n':eval=frame:precision=fixed
        volume=0.1:enable='between(t,0.1,0.3)'
        afade=t=in:ss=0:d=0.3
        afade=t=out:st=0.3:d=0.2
        afade=t=out:st=0.2:d=0.2:silence=0.1:unity=0.9
        afade=t=in:st=0.2:d=0.2:silence=0.1:unity=0.9
        aformat=s32,afade=d=0.5:curve=qsin
        aformat=s16p,afade=d=0.5:curve=esin
        aformat=s32p,afade=d=0.5:curve=hsin
        aformat=dbl,afade=d=0.5:curve=log
        aformat=dblp,afade=d=0.5:curve=ipar
        aformat=flt,afade=d=0.5:curve=qua
        aformat=fltp,afade=d=0.5:curve=cub
        afade=d=0.5:curve=squ
        afade=d=0.5:curve=cbr
        afade=d=0.5:curve=par
        afade=d=0.5:curve=exp
        afade=d=0.5:curve=iqsin
        afade=d=0.5:curve=ihsin
        afade=d=0.5:curve=dese
        afade=d=0.5:curve=desi
        afade=d=0.5:curve=losi
        afade=d=0.5:curve=sinc
        afade=d=0.5:curve=isinc
        afade=d=0.5:curve=quat
        afade=d=0.5:curve=quatr
        afade=d=0.5:curve=qsin2
        afade=d=0.5:curve=hsin2
        afade=d=0.5:curve=nofade
        pan=stereo|c0=c1|c1=c0
        pan=mono|c0=0.5*c0+0.5*c1
        pan=mono|c0<c0+c1
        pan=1c|c0=0.9*c0+0.1*c1
        pan=stereo|FL=FL-FR|FR=-1*FR
        pan=5.1|c0=c0|c1=c1|c2=c0
        pan=stereo|c1=c0
        aformat=s32,pan=mono|c0=0.5*c0+0.3*c1
        aformat=s16p,pan=mono|c0=0.5*c0+0.3*c1
        aformat=dbl,pan=stereo|c0=0.5*c0+0.3*c1|c1=c1
        aformat=s64,pan=stereo|c0=c1|c1=c0
        aformat=u8,pan=mono|c0=0.5*c0+0.3*c1
        """;

    private const string MixList = """
        asplit[a][b];[b]volume=0.3[c];[a][c]amix
        asplit[a][b];[b]atrim=end=0.3[c];[a][c]amix
        asplit[a][b];[b]atrim=end=0.3[c];[c][a]amix
        asplit[a][b];[b]atrim=end=0.3[c];[c][a]amix=duration=first
        asplit[a][b];[b]atrim=end=0.3[c];[a][c]amix=duration=shortest
        asplit[a][b];[b]atrim=end=0.3[c];[c][a]amix=dropout_transition=0.1
        asplit[a][b];[b]atrim=end=0.3[c];[a][c]amix=dropout_transition=0
        asplit[a][b];[b]atrim=end=0.3[c];[a][c]amix=normalize=0
        asplit[a][b];[b]atrim=end=0.3[c];[a][c]amix=weights=1|-0.3
        asplit=3[a][b][c];[b]atrim=end=0.3[d];[c]atrim=0.1:0.2[e];[a][d][e]amix=inputs=3:weights=1|0.5
        asplit=3[a][b][c];[b]atrim=end=0.3[d];[c]atrim=0.1:0.2[e];[e][d][a]amix=inputs=3:weights=1|0.5
        aformat=dbl,asplit[a][b];[a][b]amix
        aformat=fltp,asplit[a][b];[a][b]amix=duration=1
        amix=inputs=1
        """;

    /// <summary>Graph and optional output options, separated by a blank.</summary>
    [Fact]
    public void Sources() => Run(SourceList, static l =>
    {
        int b = l.IndexOf(' ');
        AssertSame(b < 0 ? l : l[..b], (b < 0 ? "" : l[b..]) + " -f framecrc", "-f lavfi");
    });

    private const string SourceList = """
        testsrc=d=1
        testsrc=d=2:s=640x480:r=30000/1001
        testsrc=s=177x91:d=0.4
        testsrc=s=1280x720:d=0.3:n=3
        testsrc2=d=1
        testsrc2=d=1:s=640x360:r=30
        testsrc2=d=1:s=99x67
        testsrc2=d=0.5:s=320x240 -pix_fmt yuv420p
        testsrc2=d=0.5:s=321x241,format=yuv420p
        testsrc2=d=0.5:s=321x241,format=yuv444p
        testsrc2=d=0.5:s=321x241,format=yuv422p10
        testsrc2=d=0.5:s=321x241,format=nv12
        testsrc2=d=0.5:s=321x241,format=p010
        testsrc2=d=0.5:s=321x241,format=rgb24
        testsrc2=d=0.5:s=321x241,format=gray
        testsrc2=d=0.5:s=321x241,format=gbrp12
        testsrc2=d=0.5:s=321x241,format=bgra
        testsrc2=d=0.5:s=321x241:alpha=100,format=yuva420p
        testsrc2=d=0.5:s=321x241:alpha=100,format=rgba
        testsrc2=d=0.5:s=321x241,format=rgb48
        testsrc2=d=0.5:s=321x241,format=yuv410p
        testsrc2=d=0.5:s=321x241,format=ya8
        testsrc2=d=0.3:s=50x20
        testsrc2=d=0.3:s=12x12
        testsrc2=d=0.3:s=1920x1080:r=60000/1001:sar=4/3
        color=red:d=0.5
        color=c=blue@0.5:s=101x57:d=0.5,format=yuva444p
        color=green:s=64x64:r=10:d=1,format=yuv420p10
        nullsrc=d=0.4,format=gray
        nullsrc=s=64x64:d=0.4,format=yuv420p,drawbox=c=red
        sine=d=1
        sine=f=1000:d=1.5:r=48000
        sine=440.33:b=4:d=2.5:r=44100
        sine=d=1:samples_per_frame=1600+n
        sine=frequency=100:sample_rate=8000:duration=0.1
        anullsrc=d=0.5
        anullsrc=cl=5.1:r=48000:n=500:d=0.5
        testsrc2=d=1[out0];sine=d=1.2[out1] -map 0
        sine=d=1[a];sine=f=700:d=1.5[b];[a][b]amix
        sine=d=1:r=48000[a];sine=f=700:d=1.5[b];[a][b]amix=duration=first:weights=0.3|1
        sine=d=1:samples_per_frame=333[a];sine=f=700:d=0.5[b];sine=f=300:d=0.8:b=2[c];[a][b][c]amix=3
        sine=d=1,aformat=s32
        sine=d=1,aformat=fltp:cl=stereo -c:a pcm_f32le
        sine=d=1,pan=5.1|c0=c0|c2=0.5*c0 -c:a pcm_f32le
        sws_flags=+accurate_rnd+bitexact;testsrc=d=1[a];testsrc2=s=64x64:d=0.5[b];[a][b]overlay=10:20
        testsrc=d=1:s=64x64[a];color=white:s=100x100:d=1[b];[b][a]overlay=x=t*20:y=n:format=yuv444
        testsrc=d=2:r=25,fps=10
        sws_flags=+accurate_rnd+bitexact;testsrc=d=1,split[a][b];[a]hflip[c];[b][c]overlay=W/2
        sws_flags=+accurate_rnd+bitexact;testsrc=d=1,split[a][b];[b][a]overlay=W/2
        sws_flags=+accurate_rnd+bitexact;testsrc=d=1,split=3[a][b][c];[b]fps=10[d];[c]hflip,trim=0.1:0.4[e];[d][a]overlay=W/2[f];[f][e]overlay=0:n
        sine=d=1,asplit[a][b];[a]volume=0.5[c];[c][b]amix
        sine=d=1,asplit[a][b];[b][a]amix
        """;

    [Fact]
    public void AutomaticConversion()
    {
        // the encoder's formats decide: av_find_best_pix_fmt_of_2 and swap_sample_fmts
        foreach (var fmt in (string[])["yuv444p", "yuv422p10le", "rgb24", "rgba", "gray", "gray16le", "bgr48le", "nv12", "yuva420p", "rgb565le", "gbrp", "yuv440p"])
        {
            string l = $"testsrc2=s=160x120:d=0.2,format={fmt}";
            foreach (var o in (string[])["-pix_fmt yuv420p", "-pix_fmt yuv444p10le", "-s 90x44 -pix_fmt rgb24", "-vf format=yuv422p|rgb24|gray16le|yuva444p|yuv420p10le", "-vf format=gray|yuv420p|rgba|gbrp10le"])
                AssertSame(l, Exact + o + " -f framecrc", "-f lavfi");
        }
    }

    /// <summary>Evaluated by both tools through sine's samples_per_frame, whose value shows as the frame size.</summary>
    [Fact]
    public void Expressions() => Run("""
        3*(4+5)^2
        gcd(48,36)*10
        if(gt(n,1),100,200)
        st(0,5);ld(0)*7
        max(2,min(5,9))*3
        floor(12.7)+ceil(3.2)+trunc(9.9)+round(2.5)
        bitand(255,60)+bitor(3,8)
        mod(77,10)*3+abs(-4)
        while(lt(ld(1),50),st(1,ld(1)+7))
        sin(PI/2)*100+hypot(3,4)
        between(5,1,9)*33+not(0)+eq(2,2)
        clip(500,10,99)
        lerp(10,20,0.5)
        1k+0x10+1Ki
        root(ld(0)-40,100)
        taylor(1,1)*100
        print(12)+sgn(-3)+squish(0)*10
        10dB*10
        atan2(1,2)*1000
        exp(5)+log(100)*3+sqrt(99)
        1M/9999
        PHI*100+E*10
        ifnot(n,77,88)
        -(-60)
        isnan(NAN)*50+isinf(INF)*40+10
        gte(3,3)*60+lte(3,2)*70+lt(1,2)
        tan(1)*100+cosh(2)*10
        """, static l => AssertSame($"sine=d=0.05:samples_per_frame='{l}'", "-f framecrc", "-f lavfi"));

    /// <summary>Damaged descriptions may only raise SharpFFException.</summary>
    [Fact]
    public void MalformedGraphs() => Fuzz(OverlayFadeDrawList + "\n" + BasicList + "\n" + EqHueLutList + "\n" + BlurList + "\n" + AudioList + "\n" + MixList + "\n" + FilterEffectTests.EffectList + "\n" + FilterEffectTests.BiquadList
        + "\n" + FilterEffectTests.RotateTileList + "\n" + FilterEffectTests.CurvesList + "\n" + FilterEffectTests.VignetteList + "\n" + FilterEffectTests.ConcatList, 6000);

    /// <summary>Damaged filter graphs either work or raise <see cref="SharpFFException"/>.</summary>
    internal static void Fuzz(string lines, int count) => Fuzz(lines.Split('\n'), count, 32, 32, 1);

    /// <summary>With a larger picture most graphs work before they are damaged; then half of the changes are only other digits.</summary>
    internal static void Fuzz(string[] lines, int count, int width, int height, int randomSeed)
    {
        bool digits = width > 32;
        string[] seeds = [.. lines.Where(static l => l.Length > 0 && l[0] != '-').Select(static l => l.StartsWith("@[0:a]") ? l[6..] : l.StartsWith("@[0:v]") ? l[6..] : l)];
        const string chars = "[]=,;:'\\@|()*+-/.0199abxyt ";
        var r = new Random(randomSeed);
        using var video = new Frame();
        video.AllocVideo(PixelFormat.Yuv420p, width, height);
        if (digits)
            for (int p = 0; p < 3; p++)
                for (int y = 0; y < (p == 0 ? height : height / 2); y++) r.NextBytes(video.Row(p, y, p == 0 ? width : width / 2)[(y & 31)..]);
        using var audio = new Frame();
        audio.AllocAudio(SampleFormat.S16, ChannelLayout.Stereo, 256, 8000);
        for (int i = 0; i < count; i++)
        {
            string seed = seeds[r.Next(seeds.Length)];
            var s = new System.Text.StringBuilder(seed);
            for (int k = r.Next(1, 4); k > 0 && s.Length > 0; k--)
                switch (r.Next(digits ? 6 : 3))
                {
                    case > 2:
                        int d = r.Next(s.Length);
                        while (d < s.Length && !char.IsAsciiDigit(s[d])) d++;
                        if (d < s.Length) s[d] = (char)('0' + r.Next(10));
                        break;
                    case 0: s.Remove(r.Next(s.Length), 1); break;
                    case 1: s.Insert(r.Next(s.Length + 1), chars[r.Next(chars.Length)]); break;
                    default: s[r.Next(s.Length)] = chars[r.Next(chars.Length)]; break;
                }
            // sizes stay small: what matters is the parser
            if (System.Text.RegularExpressions.Regex.IsMatch(s.ToString(), @"\d{4}|pad|dB")) continue;
            // damaged options must not write files into the current directory
            if (System.Text.RegularExpressions.Regex.IsMatch(s.ToString(), @"(ssim|ssim360|psnr|xpsnr|identity|msad|corr|vmafmotion)(@\w*)?=[^=:,;\[\]]*([:,;\[]|$)|[=:](stats_file|filename|file|plot|f)=")) continue;
            foreach (var f in digits ? (Frame[])[video] : [video, audio])
                try
                {
                    using var g = new FilterGraph();
                    g.Parse(s.ToString());
                    if (g.OpenInputs.Count != 1 || g.OpenOutputs.Count != 1) continue;
                    var input = g.AddInput(new BufferSource(f, new(1, 25), new(25, 1)), g.OpenInputs[0].Filter, g.OpenInputs[0].Pad);
                    var output = g.AddOutput(g.OpenOutputs[0].Filter, g.OpenOutputs[0].Pad);
                    g.Configure();
                    using var t = new Frame();
                    for (int n = 0; n < 3; n++)
                    {
                        t.Ref(f);
                        t.Pts = n;
                        input.Push(t);
                    }
                    input.Close(3);
                    for (int n = 0; n < 100 && output.Pull(t); n++) t.Unref();
                }
                catch (SharpFFException) { }
                catch (Exception e) { Assert.Fail($"{s}: {e}"); }
        }
    }
}
