namespace SharpFF.Tests;

/// <summary>Differences between C and port that a side by side review of the video filters and the scaler found.</summary>
public class VideoReviewTests
{
    /// <summary>Chroma positions, interlaced scaling, scaler choice, gamma, alpha blending, matrices and ranges of vf_scale.</summary>
    [Fact]
    public void Scale() => VideoGraph.Run("""
        scale=100:80:out_chroma_loc=center
        scale=100:80:in_chroma_loc=topleft:out_chroma_loc=bottom
        scale=100:80:in_h_chr_pos=128:in_v_chr_pos=0:out_h_chr_pos=0:out_v_chr_pos=256
        scale=100:80:interl=1
        setfield=tff,scale=100:80:interl=-1
        scale=100:80:scaler=point:scaler_sub=lanczos
        scale=100:80:scaler=bilinear
        scale=100:80:gamma=1
        scale=1280:1280:out_color_matrix=bt709,scale=2:2:flags=lanczos+accurate_rnd+bitexact
        ! scale=100:80:out_color_matrix=auto
        scale=out_color_matrix=bt709:out_range=pc
        scale=out_primaries=bt709:out_transfer=bt709
        format=yuva420p,scale=100:80:alphablend=uniform_color,format=yuv420p
        format=rgba,scale=alphablend=checkerboard:flags=accurate_rnd+bitexact,format=rgb24
        format=gbrap,scale=100:80:alphablend=uniform_color,format=gbrp
        format=ya8,scale=100:80:alphablend=checkerboard,format=gray
        format=yuva444p10,scale=alphablend=uniform_color,format=yuv444p10
        format=pal8,scale
        format=pal8,scale=100:80
        -sws_flags bilinear+accurate_rnd+bitexact -vf scale=100:80
        -src_range 1 -dst_range 0 -s 100x80
        -scaler point -s 100x80
        -alphablend uniform_color -vf format=yuva420p,scale=100:80 -pix_fmt yuv420p
        ! scale=100:80:flags=direct_bgr
        ! scale=100:80:out_color_matrix=99
        """);

    /// <summary>The limits of options that the port reads from hand-written lists, and values read from a file.</summary>
    [Fact]
    public void Options() => VideoGraph.Run("""
        ! fade=s=-1
        ! fade=n=0
        ! unsharp=lx=2
        ! unsharp=la=9
        ! tile=1x1:padding=2000
        ! pad=aspect=-1
        ! transpose=dir=9
        ! yadif=mode=7
        ! bwdif=parity=3
        ! vignette=aspect=-1
        ! fps=round=9
        ! trim=start_frame=-5
        ! trim=duration_end_pts=5
        ! fade=/type=/nonexistent
        format=0
        rotate=a=0.3:ow=0
        rotate=a=0.3:oh=-5:ow=40
        """);

    /// <summary>A command moves the end of the range.</summary>
    [Fact]
    public void TrimCommand() => VideoGraph.Run("""
        sendcmd=c='0.35¶trim¶end_pts¶7',trim=start_pts=2
        """);

    /// <summary>Two inputs of different time bases and lengths: the output uses the time base of the synchroniser.</summary>
    [Fact]
    public void TimeBases() => VideoGraph.Run("""
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]hysteresis
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]limitdiff
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]maskedthreshold
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]midequalizer
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]morpho
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]mix=inputs=2
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]premultiply
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]varblur
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]guided=guidance=on
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];testsrc2=s=64x48:r=3:d=1,format=yuv420p,vflip[c];[a][b][c]xmedian=3
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];testsrc2=s=64x48:r=3:d=1,format=yuv420p,vflip[c];[a][b][c]displace
        p testsrc2=s=64x48:r=10:d=0.5,format=yuv420p[a];testsrc2=s=64x48:r=7:d=0.7,format=yuv420p,hflip[b];[a][b]xpsnr
        nullsink;testsrc2=s=64x48:r=10:d=0.5,format=gbrp[a];testsrc2=s=64x48:r=7:d=0.7,format=gbrp,hflip[b];testsrc2=s=64x48:r=3:d=1,format=gbrp,vflip[c];[a][b][c]colormap=patch_size=20x20,format=gbrp
        """);

    [Fact]
    public void Pictures() => VideoGraph.Run("""
        format=rgba,il=l=i:a=d
        format=rgba,il=l=i
        format=gbrap,rgbashift=ah=3:av=5:edge=wrap
        format=gbrap10,rgbashift=ah=-3:av=-5:rh=4:edge=wrap
        format=gray,oscilloscope
        format=gray16,oscilloscope=st=0
        scale=640:480,format=gray,pixscope
        format=yuva420p,setparams=alpha_mode=premultiplied,pad=200:200:5:6:red@0.5
        format=rgba,setparams=alpha_mode=premultiplied,rotate=0.3:c=green@0.3
        scale=2:2,readvitc
        scale=3:5:flags=accurate_rnd,readvitc
        """);

    /// <summary>Conversions between primaries and transfer characteristics, which go through a 3D table.</summary>
    [Fact]
    public void Colours() => VideoGraph.Run("""
        setparams=range=tv:color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,scale=out_primaries=bt709:out_transfer=bt709
        setparams=range=tv:color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,format=yuv420p10,scale=out_primaries=bt709:out_transfer=bt709:intent=perceptual,format=yuv420p
        setparams=range=tv:color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc,scale=100:80:out_primaries=bt709:out_transfer=iec61966-2-1:intent=saturation,format=rgb24
        setparams=color_primaries=bt470m:color_trc=bt470m,scale=out_primaries=smpte431:out_transfer=smpte428:intent=absolute_colorimetric
        setparams=color_primaries=bt709:color_trc=linear:field_mode=tff,format=gbrp10,scale=out_primaries=film:out_transfer=arib-std-b67,format=rgba64
        setparams=color_primaries=bt709:color_trc=bt470bg,format=rgba64,scale=out_primaries=smpte432:out_transfer=smpte2084:intent=perceptual
        format=xyz12,scale=out_primaries=bt2020:out_transfer=smpte240m,format=yuv444p
        setparams=color_primaries=bt2020:color_trc=smpte2084,format=gray
        format=gray,setparams=color_primaries=bt2020:color_trc=smpte2084,format=yuv420p
        setparams=color_primaries=bt2020:color_trc=smpte2084,format=monow
        ! setparams=color_trc=log100,format=rgb24
        format=yuv444p16,chromahold=color=blue:similarity=0.1:blend=0.5
        format=yuva420p16,chromahold=color=0x00ffff:yuv=1:similarity=0.3:blend=0.5
        """);

    /// <summary>The brightness of each picture from HDR10+ metadata.</summary>
    [Theory]
    [InlineData("hevc/hdr10_plus_h265_sample.hevc", "scale=320:180:intent=perceptual:out_primaries=bt709:out_transfer=bt709,format=yuv420p")]
    [InlineData("hevc/hdr10_plus_h265_sample.hevc", "scale=320:180:out_transfer=arib-std-b67")]
    [InlineData("mkv/hdr10_plus_vp9_sample.webm", "scale=320:180:intent=saturation:out_primaries=smpte432:out_transfer=iec61966-2-1")]
    public void DynamicHdr(string file, string filter) => Reference.AssertSame(Reference.Fate(file), $"-sws_flags bicubic+accurate_rnd+bitexact -vf {filter} -f framecrc");

    /// <summary>The view of a multiview picture in the expression of select.</summary>
    [Fact]
    public void SelectView() => Reference.AssertSame(Reference.Fate("hevc-conformance/MVHEVCS_F.bit"), "-vf select=eq(view\\,1) -f framecrc", "-view_ids -1");

    /// <summary>10 bit samples above 1023 do not count for the brightness.</summary>
    [Fact]
    public void DeflickerLargeSamples()
    {
        string file = Path.Combine(Path.GetTempPath(), $"deflicker-{Guid.NewGuid():N}.raw");
        try
        {
            var r = new Random(3);
            int[] values = [5, 300, 900, 1023, 1024, 5000, 65535];
            File.WriteAllBytes(file, [.. Enumerable.Range(0, 32 * 24 * 16).Select(_ => values[r.Next(values.Length)]).SelectMany(static v => new[] { (byte)v, (byte)(v >> 8) })]);
            Reference.AssertSame(file, "-vf deflicker=size=3 -f framecrc", "-f rawvideo -pix_fmt gray10le -s 32x24");
        }
        finally { File.Delete(file); }
    }

    /// <summary>The scopes choose their output from what the filters before them offer, which another filter may narrow down first.</summary>
    [Fact]
    public void ScopeFormats() => VideoGraph.Run("""
        format=yuv420p10,lut,waveform
        format=yuv420p,lut,waveform=filter=flat
        format=gbrp10,lut,waveform=input=all
        format=yuv420p,lut,vectorscope
        format=yuv444p10,lut,histogram
        ! format=yuv420p16,lut,waveform
        """);

    /// <summary>With a padding larger than the width nothing is output before the end.</summary>
    [Fact]
    public void TiltAndShiftPadding() => VideoGraph.Run("""
        scale=40:24,format=yuv444p,tiltandshift=pad=42
        scale=40:24,format=yuv420p,tiltandshift=pad=40
        """);

    /// <summary>A command changes what a filter computed from its options.</summary>
    [Fact]
    public void Commands() => VideoGraph.Run("""
        sendcmd=c='0.15¶convolution¶0rdiv¶0.2',convolution
        sendcmd=c='0.15¶fillborders¶left¶9',fillborders=left=3:right=3
        sendcmd=c='0.15¶fillborders¶mode¶mirror',fillborders=left=3:top=5
        sendcmd=c='0.15¶yaepblur¶radius¶6',yaepblur
        sendcmd=c='0.25¶tmix¶scale¶0.5',tmix
        sendcmd=c='0.15¶tblend¶all_mode¶average',tblend=all_mode=difference
        sendcmd=c='0.15¶tblend¶c0_expr¶A/2',tblend=all_expr=B
        sendcmd=c='0.15¶swaprect¶x1¶10',swaprect=w=16:h=16:x2=32:y2=8
        sendcmd=c='0.15¶curves¶master¶0.5/0.2',curves=preset=vintage
        """);

    /// <summary>Times before zero, missing times and filters that stop using a second picture.</summary>
    [Fact]
    public void Times() => VideoGraph.Run("""
        setpts=PTS-3,fade=in:0:4
        setpts=PTS-3,fade=t=out:st=0.1:d=0.2
        setpts='if(eq(N,1),NAN,PTS)',settb=1/1000
        setpts='if(eq(N,1),NAN,PTS)',premultiply=inplace=1
        bm3d=enable='gt(t,0.2)'
        null,waveform
        nullsink;testsrc2=s=64x48:r=10:d=0.5,format=gray[a];testsrc2=s=64x48:r=10:d=0.2,format=gray,hflip[b];[a][b]hysteresis=eof_action=endall
        nullsink;testsrc2=s=64x48:r=10:d=0.5,scale=1:1,format=yuv420p[a];testsrc2=s=64x48:r=10:d=0.5,scale=1:1,format=yuv420p,negate[b];[a][b]xfade=circleopen:offset=0.1:duration=0.3
        nullsink;testsrc2=s=64x48:r=10:d=0.5,format=gbrp[a];testsrc2=s=64x48:r=10:d=0.1,format=gbrp,hflip[b];testsrc2=s=64x48:r=10:d=0.1,format=gbrp,vflip[c];[a][b][c]colormap=patch_size=20x20
        """);

    /// <summary>C reads a null pointer here; the port passes the picture on or fills it.</summary>
    [Theory]
    [InlineData("[a][b]hysteresis=eof_action=pass")]
    [InlineData("[b]split[c][d];[a][c][d]displace")]
    [InlineData("[b]format=gray16,split[c][d];[a][c][d]remap")]
    public void MissingPicture(string graph)
    {
        Assert.Equal(0, Tool.Program.Main(["-v", "error", "-filter_complex", "testsrc2=s=64x48:r=10:d=0.5,format=gbrp[a];testsrc2=s=64x48:r=10:d=0.2,format=gbrp,setpts=PTS+2[b];" + graph, "-f", "null", "-"]));
    }

    /// <summary>A file that cannot be read gives the exit status of C.</summary>
    [Fact]
    public void Files() => VideoGraph.Run("""
        ! lut3d=/nonexistent.cube
        ! lut3d=file=
        ! curves=psfile=/nonexistent.acv
        ! sendcmd=f=/nonexistent
        ! selectivecolor=psfile=/nonexistent
        ! psnr=stats_file=/nonexistent/x,null
        """);
}
