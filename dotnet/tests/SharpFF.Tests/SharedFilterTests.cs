using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

/// <summary>The filters of the f_*.c files, for sound and pictures, and run-time commands.</summary>
public class SharedFilterTests
{
    private static readonly string s_movie = Reference.Media("filter_movie.mkv", $"-i {FilterTests.Video} -i {FilterTests.Stereo} -bitexact -c:v ffv1 -g 5 -c:a flac");
    private static readonly string s_avi = Reference.Media("filter_movie.avi", $"-i {FilterTests.Video} -i {FilterTests.Stereo} -bitexact -c:v mjpeg -c:a pcm_s16le");

    [Fact] public void Audio() => Run(AudioList, static l => GraphCompare.Audio(l));
    [Fact] public void Video() => Run(VideoList, static l => Same(FilterTests.Video, l, "-f framecrc"));
    [Fact] public void Several() => Run(SeveralList, static l => Same(FilterTests.Stereo, l, "-f framecrc"));
    /// <summary>Filters that take blocks get their commands at once: later, the threads of the C tool decide which block is the first with the new value.</summary>
    [Fact] public void Commands() => Run(CommandList, static l => Same(FilterTests.Stereo, l, PcmOut, !l.Contains("amix") && !l.Contains("anlmdn")));
    [Fact] public void Movie() => Run(MovieList, static l => Same("", l.Replace("@M", s_movie).Replace("@A", s_avi).Replace("@W", FilterTests.Mono32), "-f framecrc"));

    /// <summary>Alone in a lavfi input, and in graphs of the tool, where the names of the ends and the queues of splits show as well.</summary>
    [Fact] public void GraphMonitor() => Run(MonitorList, static l => Same("", l, "-f framecrc"));

    /// <summary>
    /// Here C does not repeat itself: its filter thread takes the next input frame before or after it asks the graph again, depending on whether the decoder
    /// thread already has it. 16 runs gave up to 3 versions of later frames and 21 to 25 frames. The first two pictures are nearly always the same; one of ten runs has to agree with the port there.
    /// </summary>
    [Fact]
    public void GraphMonitorEnds() => Run(MonitorEndsList, static l =>
    {
        static string First(byte[] d) => string.Join('\n', System.Text.Encoding.ASCII.GetString(d).Split('\n').Where(static x => x.StartsWith('#') || x.StartsWith("0, ")).TakeWhile(static x => !x.StartsWith("0,          2")));
        const string o = "-c:a pcm_s16le -f framecrc";
        string port = First(Port(FilterTests.Stereo, l, o)), c = "";
        Assert.Contains("0,          1,          1,", port);
        for (int run = 0; run < 10 && c != port; run++) c = First(C(FilterTests.Stereo, l, o, false));
        Assert.Equal(c, port);
    });

    /// <summary>C aborts when streamselect has several outputs (assertion in framesync.c); these must work.</summary>
    [Fact]
    public void SelectSeveral()
    {
        byte[] a = Port(FilterTests.Stereo, "@[0:a]asplit[a][b];[b]volume=0.1[c];[a][c]astreamselect=map='1 0'[x][y];[y]anullsink;[x]anull", PcmOut);
        Assert.Equal(C(FilterTests.Stereo, "volume=0.1", PcmOut, false).Length, a.Length);
    }

    internal const string AudioList = """
        anull,ametadata=add:key=foo:value=bar,ametadata=print
        astats=metadata=1:reset=1,ametadata=print
        astats=metadata=1,ametadata=select:key=lavfi.astats.Overall.Peak_level:value=-10:function=less,ametadata=print:key=lavfi.astats.Overall.Peak_level
        astats=metadata=1,ametadata=select:key=lavfi.astats.Overall.RMS_level:value=-10:function=greater
        ametadata=add:key=a:value=10,ametadata=add:key=b:value=2,ametadata=add:key=c:value=3,ametadata=modify:key=a:value=7,ametadata=print,ametadata=delete:key=c:value=3.0:function=equal,ametadata=print,ametadata=delete,ametadata=print
        ametadata=add:key=a:value=abcdef,ametadata=print:key=a:value=abc:function=starts_with,ametadata=print:key=a:value=def:function=ends_with,ametadata=print:key=a:value=def,ametadata=print:file=-:enable=0
        ametadata=add:key=a:value=10:enable='lt(n,3)',ametadata=print:key=a:value=3:function=expr:expr='gt(VALUE1,VALUE2*2)'
        ashowinfo
        asetnsamples=1000:p=0,ashowinfo
        asidedata=delete
        asidedata=delete:type=REPLAYGAIN
        asidedata=select:type=5
        aperms=ro:seed=1,volume=0.5
        aperms=random:seed=5,volume=0.5,aperms=toggle:seed=2,volume=0.7,aperms=rw:seed=3,aecho
        aperms=none:seed=1:enable='gt(t,0.2)',areverse
        arealtime=speed=100,volume=0.5
        arealtime=limit=1:speed=50
        acue=cue=1000000
        acue=cue=1000000:preroll=0.1:buffer=0.2
        alatency
        atempo=1.5,alatency
        aloop=loop=2:size=1000
        aloop=loop=2:size=1000:start=500
        aloop=loop=3:size=5000:start=3000
        aloop=loop=1:size=100:start=500
        aloop=loop=-1:size=3000:start=100,atrim=end_sample=50000
        aloop=loop=2:size=1000000
        aloop=loop=2:size=10000:time=0.2
        aloop=loop=2:size=10000:time=0.2:start=-1
        aloop=loop=2:size=2000:start=-1:time=0.1
        aloop=loop=0:size=2000
        aloop=loop=1
        aloop=loop=-1:size=1000000,atrim=end_sample=80000
        asetpts=N+1000,aloop=loop=1:size=3000:start=100
        """;

    internal const string VideoList = """
        loop=loop=2:size=3:start=1
        loop=loop=1:size=30:start=0
        loop=loop=-1:size=2:start=0,trim=end_frame=20
        loop=loop=1:size=4:time=0.2
        loop=loop=3
        @[0:v]segment=timestamps=0.2[a][b];[a]vflip[c];[c][b]interleave
        @[0:v]split[a][b];[b]setpts=PTS+0.5[c];[a][c]interleave
        @[0:v]split=3[a][b][c];[b]trim=end_frame=3[d];[c]vflip[e];[a][d][e]interleave=n=3:duration=shortest
        @[0:v]split=3[a][b][c];[b]trim=end_frame=3[d];[c]vflip[e];[a][d][e]interleave=n=3:duration=first
        @[0:v]split[a][b];[b]vflip[c];[a][c]streamselect=map=1
        @[0:v]split[a][b];[b]vflip[c];[a][c]streamselect=inputs=2:map=0
        @[0:v]split[a][b];[b]vflip[c];[a]sendcmd=c='0.2 streamselect map 1;0.4 streamselect map 0'[d];[d][c]streamselect=map=0
        @[0:v]split[a][b];[b]vflip,fps=50[c];[a][c]streamselect=map=1
        metadata=mode=add:key=a:value=b,metadata=print:file=-
        metadata=mode=add:key=a:value=b,metadata=mode=select:key=a:value=c
        metadata=mode=add:key=a:value=1.5,metadata=mode=select:key=a:value=1.2:function=greater
        sidedata=mode=select:type=DISPLAYMATRIX
        sidedata=mode=delete
        sidedata=mode=delete:type=A53_CC
        perms=ro,vflip
        perms=random:seed=3,vflip
        perms=toggle
        perms=rw
        cue=cue=0
        cue=cue=0:preroll=0.2:buffer=0.4
        latency
        realtime=speed=100
        realtime=limit=0.01
        bench=start,vflip,bench=stop
        sendcmd=c='0.1-0.3 [enter] vflip enable 0\, [leave] vflip enable 1',vflip
        metadata=mode=add:key=k:value=20:enable=gt(t\,0.3),drawgraph=k:s=200x100
        metadata=mode=add:key=k:value=100,metadata=mode=add:key=j:value=30,metadata=mode=modify:key=k:value=200:enable=gt(t\,0.3),drawgraph=m1=k:m2=j:fg2=0xff00ff80:mode=dot:slide=scroll:s=64x50:bg=black:min=0:max=255:rate=10
        metadata=mode=add:key=k:value=100,metadata=mode=add:key=j:value=30,metadata=mode=modify:key=k:value=200:enable=gt(t\,0.3),drawgraph=m1=k:mode=bar:slide=replace:s=8x50
        metadata=mode=add:key=k:value=100,metadata=mode=add:key=j:value=30,metadata=mode=modify:key=k:value=200:enable=gt(t\,0.3),drawgraph=m1=k:mode=bar:slide=rscroll:s=8x50
        metadata=mode=add:key=k:value=100,metadata=mode=add:key=j:value=30,metadata=mode=modify:key=k:value=200:enable=gt(t\,0.3),drawgraph=m1=k:mode=line:slide=frame:s=6x50
        metadata=mode=add:key=k:value=100,metadata=mode=add:key=j:value=30,metadata=mode=modify:key=k:value=200:enable=gt(t\,0.3),drawgraph=m1=k:mode=line:slide=picture:s=6x50
        """;

    internal const string SeveralList = """
        @[0:a]asegment=samples=5000|12000[a][b][c];[a]volume=0.5[x];[x][b][c]concat=n=3:v=0:a=1
        @[0:a]asegment=samples=5000|+7000|3000[a][b][c][d];[a][b][c][d]concat=n=4:v=0:a=1
        @[0:a]asegment=timestamps=0.1|0.35[a][b][c];[c]asetpts=PTS-STARTPTS[x];[x]anull[y];[b]anullsink;[a]anullsink;[y]anull
        @[0:a]asegment=timestamps=0.1|+0.2[a][b][c];[a][b][c]concat=n=3:v=0:a=1
        @[0:a]asplit[a][b];[b]adelay=100:all=1[c];[a][c]ainterleave
        @[0:a]asplit=3[a][b][x];[b]asetnsamples=700:p=0[c];[a][c][x]ainterleave=n=3:duration=shortest
        @[0:a]asplit[a][b];[b]atrim=end_sample=5000[c];[c][a]ainterleave=duration=first
        @[0:a]asplit[a][b];[b]atrim=end_sample=5000[c];[c][a]ainterleave=duration=longest
        @[0:a]asplit[a][b];[b]volume=0.1[c];[a][c]astreamselect=map=1
        @[0:a]asplit[a][b];[b]asetnsamples=777:p=0,volume=0.1[c];[a][c]astreamselect=map=1
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=60x50
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=20x50:mode=dot:slide=replace:r=50
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=20x50:mode=line:slide=scroll:r=50:bg=red@0.3
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=20x50:mode=line:slide=rscroll:r=50:fg1=0xff000000+VAL*100
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=20x50:mode=line:slide=picture:r=50
        @[0:a]astats=metadata=1:reset=1,adrawgraph=m1=lavfi.astats.Overall.Peak_level:m2=lavfi.astats.Overall.RMS_level:min=-60:max=0:s=60x50:mode=bar:slide=picture
        @[0:a]adrawgraph=m1=x:s=60x50:slide=picture
        """;

    internal const string CommandList = """
        @[0:a]asendcmd=c='0.1-0.3 [enter] volume volume 0.3\, [leave] volume volume 0.9;0.4 volume volume 1.5',volume=0.5
        @[0:a]asendcmd=c='0.1-0.5 [expr] volume volume TI*2-W+H+N/100',volume=0.5
        @[0:a]asendcmd=c='0.1-0.5 [enter+expr] volume@a volume 0.1+TI',volume@a=0.5,volume=2
        @[0:a]asendcmd=c='0.1 all volume 0.1',volume=0.5,volume=0.7
        @[0:a]asendcmd=c='0.1 foo volume 0.1\,volume volume xx\,volume foo 1',volume=0.5,volume=0.7
        @[0:a]asendcmd=c='0.1 volume volume t;0.2 volume enable 0;0.3 volume enable 1',volume=0.5:eval=frame
        @[0:a]asendcmd=c='0.2 asetpts expr PTS+100',asetpts=N
        @[0:a]asendcmd=c='0.2 afade curve exp\, afade nb_samples 30000\, afade t out',afade=in:0:20000
        @[0:a]asendcmd=c='0.2 atempo tempo 1.3;0.4 atempo tempo 0.7',atempo=0.8
        @[0:a]asendcmd=c='0.2 amix weights 0.3|2;0.4 amix normalize 0',asplit[a][b];[b]volume=0.5[c];[a][c]amix
        @[0:a]asendcmd=c='0.2 amix weights 0.3|2',asplit[a][b];[b]areverse[c];[a][c]amix
        @[0:a]asendcmd=c='0.1 acompressor level_in 3\,acompressor mode upward\,acompressor threshold 1\,acompressor ratio 5\,acompressor attack 41',acompressor
        @[0:a]asendcmd=c='0.1 acompressor release 501\,acompressor makeup 3\,acompressor knee 6.65686\,acompressor link maximum\,acompressor detection rms',acompressor
        @[0:a]asendcmd=c='0.1 acompressor level_sc 3\,acompressor mix 0.5',acompressor
        @[0:a]asendcmd=c='0.1 acrusher level_in 3\,acrusher level_out 3\,acrusher bits 17\,acrusher mix 1\,acrusher mode log',acrusher
        @[0:a]asendcmd=c='0.1 acrusher dc 3\,acrusher aa 1\,acrusher samples 3\,acrusher lfo 1\,acrusher lforange 41',acrusher
        @[0:a]asendcmd=c='0.1 acrusher lforate 1.6',acrusher
        @[0:a]asendcmd=c='0.1 adenorm level -701\,adenorm type pulse',adenorm
        @[0:a]asendcmd=c='0 adrc attack 101\,adrc release 201',adrc
        @[0:a]asendcmd=c='0.1 adynamicequalizer threshold 1\,adynamicequalizer dfrequency 2001\,adynamicequalizer dqfactor 3\,adynamicequalizer tfrequency 2001\,adynamicequalizer tqfactor 3',adynamicequalizer
        @[0:a]asendcmd=c='0.1 adynamicequalizer attack 41\,adynamicequalizer release 401\,adynamicequalizer ratio 3\,adynamicequalizer makeup 1\,adynamicequalizer range 101',adynamicequalizer
        @[0:a]asendcmd=c='0.1 adynamicequalizer mode boostabove\,adynamicequalizer dftype peak\,adynamicequalizer tftype highshelf\,adynamicequalizer auto adaptive',adynamicequalizer
        @[0:a]asendcmd=c='0.1 adynamicsmooth sensitivity 5\,adynamicsmooth basefreq 44101',adynamicsmooth
        @[0:a]asendcmd=c='0.1 aemphasis level_in 3\,aemphasis level_out 3\,aemphasis mode production\,aemphasis type 75kf',aemphasis
        @[0:a]asendcmd=c='0.1 aexciter level_in 3\,aexciter level_out 3\,aexciter amount 3\,aexciter drive 10\,aexciter blend 1',aexciter
        @[0:a]asendcmd=c='0.1 aexciter freq 12000\,aexciter ceil 19999\,aexciter listen 1',aexciter
        @[0:a]asendcmd=c='0 afftdn noise_reduction 25\,afftdn noise_floor -99\,afftdn residual_floor -75\,afftdn track_noise 1\,afftdn track_residual 1',afftdn
        @[0:a]asendcmd=c='0 afftdn output_mode n\,afftdn adaptivity 1\,afftdn floor_offset 2\,afftdn noise_link average\,afftdn sample_noise end',afftdn
        @[0:a]asendcmd=c='0 afftdn gain_smooth 1',afftdn
        @[0:a]asendcmd=c='0.1 afreqshift shift 1\,afreqshift level 0.5\,afreqshift order 16',afreqshift
        @[0:a]asendcmd=c='0 afwtdn sigma 1\,afwtdn percent 100\,afwtdn profile 1\,afwtdn adaptive 1\,afwtdn softness 3',afwtdn
        @[0:a]asendcmd=c='0.1 agate level_in 3\,agate mode upward\,agate range 1\,agate threshold 1\,agate ratio 5',agate
        @[0:a]asendcmd=c='0.1 agate attack 41\,agate release 501\,agate makeup 3\,agate knee 6.65685\,agate detection rms',agate
        @[0:a]asendcmd=c='0.1 agate link maximum\,agate level_sc 3',agate
        @[0:a]asendcmd=c='0.1 alimiter level_in 3\,alimiter level_out 3\,alimiter limit 0.5\,alimiter release 101\,alimiter asc 1',alimiter
        @[0:a]asendcmd=c='0.1 alimiter asc_level 1\,alimiter level 0\,alimiter latency 1',alimiter
        @[0:a]asendcmd=c='0 anlmdn strength 1.00002\,anlmdn patch 4001\,anlmdn research 12001\,anlmdn output n\,anlmdn smooth 23',anlmdn
        @[0:a]asendcmd=c='0.1 aphaseshift shift 1\,aphaseshift level 0.5\,aphaseshift order 16',aphaseshift
        @[0:a]asendcmd=c='0 apsyclip level_in 3\,apsyclip level_out 3\,apsyclip clip 0.5\,apsyclip diff 1\,apsyclip adaptive 1',apsyclip
        @[0:a]asendcmd=c='0 apsyclip iterations 20\,apsyclip level 1',apsyclip
        @[0:a]asendcmd=c='0 asetnsamples nb_out_samples 2049\,asetnsamples pad 0',asetnsamples
        @[0:a]asendcmd=c='0.1 asoftclip type erf\,asoftclip threshold 0.5\,asoftclip output 3\,asoftclip param 3',asoftclip
        @[0:a]asendcmd=c='0.1 asubboost dry 0.5\,asubboost wet 0.5\,asubboost boost 5\,asubboost decay 1\,asubboost feedback 1',asubboost
        @[0:a]asendcmd=c='0.1 asubboost cutoff 201\,asubboost slope 1\,asubboost delay 41',asubboost
        @[0:a]asendcmd=c='0.1 asubcut cutoff 41\,asubcut order 20\,asubcut level 0.5',asubcut
        @[0:a]asendcmd=c='0.1 asupercut cutoff 40001\,asupercut order 20\,asupercut level 0.5',asupercut
        @[0:a]asendcmd=c='0.1 asuperpass centerf 2001\,asuperpass order 9\,asuperpass qfactor 3\,asuperpass level 2',asuperpass
        @[0:a]asendcmd=c='0.1 asuperstop centerf 2001\,asuperstop order 9\,asuperstop qfactor 3\,asuperstop level 2',asuperstop
        @[0:a]asendcmd=c='0.1 atilt freq 20001\,atilt slope 1\,atilt width 2001\,atilt order 11\,atilt level 3',atilt
        @[0:a]asendcmd=c='0.1 compensationdelay mm 1\,compensationdelay cm 1\,compensationdelay m 1\,compensationdelay dry 1\,compensationdelay wet 0.5',compensationdelay
        @[0:a]asendcmd=c='0.1 compensationdelay temp 41',compensationdelay
        @[0:a]asendcmd=c='0.1 crossfeed strength 1\,crossfeed range 1\,crossfeed slope 1\,crossfeed level_in 1\,crossfeed level_out 0.5',crossfeed
        @[0:a]asendcmd=c='0.1 crystalizer i 5\,crystalizer c 0',crystalizer
        @[0:a]asendcmd=c='0 dialoguenhance original 0.5\,dialoguenhance enhance 3\,dialoguenhance voice 5',dialoguenhance
        @[0:a]asendcmd=c='0 dynaudnorm framelen 1001\,dynaudnorm gausssize 63\,dynaudnorm peak 1\,dynaudnorm maxgain 21\,dynaudnorm targetrms 1',dynaudnorm
        @[0:a]asendcmd=c='0 dynaudnorm coupling 0\,dynaudnorm correctdc 1\,dynaudnorm altboundary 1\,dynaudnorm compress 1\,dynaudnorm threshold 1',dynaudnorm
        @[0:a]asendcmd=c='0 dynaudnorm overlap 0.7',dynaudnorm
        @[0:a]asendcmd=c='0.1 extrastereo m 6\,extrastereo c 0',extrastereo
        @[0:a]asendcmd=c='0.1 silenceremove start_threshold 1\,silenceremove start_mode all\,silenceremove stop_threshold 1\,silenceremove stop_mode all',silenceremove
        @[0:a]asendcmd=c='0 speechnorm peak 1\,speechnorm expansion 5\,speechnorm compression 5\,speechnorm threshold 1\,speechnorm raise 1',speechnorm
        @[0:a]asendcmd=c='0 speechnorm fall 1\,speechnorm invert 1\,speechnorm link 1\,speechnorm rms 1',speechnorm
        @[0:a]asendcmd=c='0.1 stereotools level_in 3\,stereotools level_out 3\,stereotools balance_in 1\,stereotools balance_out 1\,stereotools softclip 1',stereotools
        @[0:a]asendcmd=c='0.1 stereotools mutel 1\,stereotools muter 1\,stereotools phasel 1\,stereotools phaser 1\,stereotools mode lr>l-r',stereotools
        @[0:a]asendcmd=c='0.1 stereotools slev 3\,stereotools sbal 1\,stereotools mlev 3\,stereotools mpan 1\,stereotools base 1',stereotools
        @[0:a]asendcmd=c='0.1 stereotools delay 1\,stereotools sclevel 3\,stereotools phase 1\,stereotools bmode_in power\,stereotools bmode_out power',stereotools
        @[0:a]asendcmd=c='0.1 stereowiden feedback 0.9\,stereowiden crossfeed 0.8\,stereowiden drymix 1',stereowiden
        @[0:a]asendcmd=c='0 surround level_in 3\,surround level_out 3\,surround lfe 0\,surround lfe_mode sub\,surround smooth 1',surround
        @[0:a]asendcmd=c='0 surround angle 181\,surround focus 1\,surround fc_in 3\,surround fc_out 3\,surround fl_in 3',surround
        @[0:a]asendcmd=c='0 surround fl_out 3\,surround fr_in 3\,surround fr_out 3\,surround sl_in 3\,surround sl_out 3',surround
        @[0:a]asendcmd=c='0 surround sr_in 3\,surround sr_out 3\,surround bl_in 3\,surround bl_out 3\,surround br_in 3',surround
        @[0:a]asendcmd=c='0 surround br_out 3\,surround bc_in 3\,surround bc_out 3\,surround lfe_in 3\,surround lfe_out 3',surround
        @[0:a]asendcmd=c='0 surround fcx 2\,surround flx 2\,surround frx 2\,surround blx 2\,surround brx 2',surround
        @[0:a]asendcmd=c='0 surround slx 2\,surround srx 2\,surround bcx 2\,surround fcy 2\,surround fly 2',surround
        @[0:a]asendcmd=c='0 surround fry 2\,surround bly 2\,surround bry 2\,surround sly 2\,surround sry 2',surround
        @[0:a]asendcmd=c='0 surround bcy 2\,surround overlap 0.7',surround
        @[0:a]asendcmd=c='0.1 virtualbass strength 1.5',virtualbass
        """;

    internal const string MovieList = """
        movie=@M
        movie=@M:s=v+a[v][a];[a]anullsink;[v]null
        movie=@M:s=dv,vflip
        movie=@M:si=0
        movie=@M:loop=3
        movie=@M:sp=0.4:loop=2
        movie=@M:s=v:f=matroska
        movie=@A:sp=0.45
        movie=@M:discontinuity=0.01
        amovie=@M
        amovie=@M:loop=3
        amovie=@M:sp=0.4
        amovie=@W:loop=2
        amovie=@M:s=v+a[v][a];[v]nullsink;[a]anull
        amovie=@W:loop=0,atrim=end_sample=200000
        amovie=@A:sp=0.45
        """;

    /// <summary>A monitor before a filter with several inputs once requested frames without end. Where the monitor
    /// feeds the main input, 12 pictures (from the second on) have other queue counts than in C; there the timestamps and the first picture are compared.
    /// C runs without SIMD, because its automatic scaling to YUV differs by 1 with it.</summary>
    [Theory]
    [InlineData("testsrc=d=1:r=10,split[a][b];[a]graphmonitor=f=all[c];[c][b]overlay", false)]
    [InlineData("testsrc=d=1:r=10,split[a][b];[a]graphmonitor=f=all[c];[b][c]overlay", true)]
    [InlineData("testsrc=d=1:r=10,split[a][b];[a]graphmonitor=f=all,scale=320:240[c];[c][b]hstack", false)]
    public async Task MonitorBeforeFrameSync(string graph, bool all)
    {
        string dll = typeof(SharpFF.Tool.Program).Assembly.Location;
        string[] args = ["-v", "error", "-f", "lavfi", "-i", graph, "-map", "0", "-bitexact", "-f", "framecrc", "-"];
        string c = System.Text.Encoding.ASCII.GetString(Reference.FFmpeg(["-cpuflags", "0", .. args]));
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
        foreach (string a in (string[])[dll, .. args]) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        string port;
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            try { port = await p.StandardOutput.ReadToEndAsync(limit.Token); }
            catch (OperationCanceledException) { p.Kill(); Assert.Fail("no end after 60 s"); throw; }
        static string[] Frames(string s) => [.. s.Split('\n').Where(static l => l.StartsWith("0,", StringComparison.Ordinal))];
        static string[] Times(string[] f) => [.. f.Select(static l => l[..l.LastIndexOf(',')])];
        string[] x = Frames(c), y = Frames(port);
        Assert.NotEmpty(x);
        Assert.Equal(Times(x), Times(y));
        Assert.Equal(all ? x : x[..1], all ? y : y[..1]);
    }

    internal const string MonitorList = """
        sine=d=1,agraphmonitor
        sine=d=1,agraphmonitor=s=320x240:o=0.5:m=compact
        sine=d=1,volume=0.5,agraphmonitor=m=nozero:f=all:r=10
        sine=d=1,volume=0.5,agraphmonitor=m=noeof+nodisabled:f=queue+frame_count_in+pts+time+timebase+format+size+rate+sample_count_in+disabled+eof:r=5
        testsrc=d=1:r=10,graphmonitor=f=all
        sine=d=1,asplit=3[a][b][c];[a]volume=0.3[x];[b]agraphmonitor=f=all[out0];[c][x]amix[out1]
        """;

    internal const string MonitorEndsList = """
        @[0:a]agraphmonitor=f=all
        @[0:a]agraphmonitor=f=all,format=gray
        @[0:a]asplit[a][b];[a]agraphmonitor=f=all[c];[b]anullsink;[c]null
        @[0:a]asplit[a][b];[a]anull[x];[b]agraphmonitor=r=50[c];[x]anullsink;[c]null
        @[0:a]asplit=3[a][b][d];[b]volume=0.5[x];[a]agraphmonitor=f=all[c];[d][x]amix,anullsink;[c]null
        """;
}
