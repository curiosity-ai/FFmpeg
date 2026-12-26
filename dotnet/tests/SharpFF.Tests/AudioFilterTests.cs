using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

/// <summary>Audio filters whose C code gives the same samples with and without its assembly: byte for byte, see <see cref="GraphCompare"/>.</summary>
public class AudioFilterTests
{
    [Fact] public void Dynamics() => Run(DynamicsList, static l => Audio(l));
    [Fact] public void Effects() => Run(EffectsList, static l => Audio(l));
    [Fact] public void Stereo() => Run(StereoList, static l => Audio(l));
    [Fact] public void Adaptive() => Run(AdaptiveList, static l => Audio(l));
    [Fact] public void Several() => Run(SeveralList, static l => Audio(l));
    [Fact] public void Repair() => Run(RepairList, static l =>
    {
        if (l.Contains("hdcd")) Same(FilterTests.Stereo, l, "-c:a pcm_s32le -f framecrc"); // it forbids conversions behind it
        else Audio(l);
    });
    [Fact] public void Sources() => Run(SourceList, static l => Same("", l, PcmOut));

    [Fact]
    public void Hdcd() => Run(HdcdList, static l =>
    {
        foreach (var f in (string[])["hdcd.flac", "hdcd-mix.flac"]) Same(Reference.Fate("filter/" + f), "atrim=end_sample=300000," + l, "-c:a pcm_s32le -f framecrc");
    });

    internal const string DynamicsList = """
        acompressor
        acompressor=threshold=0.05:ratio=8:attack=1:release=50:link=maximum:detection=peak:makeup=3:mix=0.7:knee=1
        acompressor=mode=upward:threshold=0.5:ratio=3:level_in=2
        asplit[a][b];[b]volume=2[c];[a][c]sidechaincompress=threshold=0.1:level_sc=3
        asplit[a][b];[b]atrim=end=0.2[c];[a][c]sidechaingate=threshold=0.6
        agate
        agate=threshold=0.3:ratio=4:mode=upward:link=maximum:detection=peak:attack=2:release=5:range=0.01
        agate=enable=gt(t\,0.2):knee=1
        asplit[a][b];[a][b]sidechaingate=threshold=0.6:enable=gt(t\,0.2)
        alimiter=limit=0.3
        alimiter=limit=0.1:attack=1:release=10:asc=1:asc_level=0.8:level=0
        alimiter=limit=0.2:latency=1:asc=1
        compand
        compand=attacks=0.1|0.02:decays=0.3|0.5:points=-90/-60|-20/-15|0/-3:soft-knee=6:gain=2:volume=-20
        compand=0.01:0.2:-70/-70|-60/-20|1/0:5:0:-90:0.05
        adynamicsmooth
        adynamicsmooth=sensitivity=10:basefreq=5000:enable=gt(t\,0.2)
        adynamicequalizer
        adynamicequalizer=threshold=5:dfrequency=500:tfrequency=700:ratio=4:range=20:mode=cutabove:auto=on:tftype=lowshelf
        adynamicequalizer=threshold=5:mode=boostbelow:auto=adaptive:tftype=highshelf:dftype=lowpass:precision=double
        adynamicequalizer=threshold=0.05:mode=boostabove:auto=disabled:dftype=peak:precision=float:enable=gt(t\,0.2)
        adynamicequalizer=mode=listen:dftype=highpass:precision=double
        aformat=channel_layouts=stereo,extrastereo
        extrastereo=m=-3:c=0
        crossfeed
        crossfeed=strength=0.8:range=0.2:slope=0.9
        crossfeed=block_size=1000
        crossfeed=block_size=333:enable=gt(t\,0.1)
        dcshift=0.3
        dcshift=-0.2:limitergain=0.05
        dcshift=0.2:limitergain=0.5
        tremolo
        tremolo=f=0.7:d=0.9
        tremolo=f=11:d=0
        vibrato
        vibrato=f=20:d=1:enable=gt(t\,0.1)
        acontrast
        aformat=dblp,acontrast=100
        aformat=flt,acontrast=0
        chorus=0.5:0.9:50|60|40:0.4|0.32|0.3:0.25|0.4|0.3:2|2.3|1.3
        chorus=0.7:0.9:55:0.4:0.25:2
        flanger
        flanger=delay=10:depth=5:regen=-50:width=90:speed=3:shape=t:phase=70:interp=quadratic
        aphaser
        aphaser=0.6:0.66:5:0.6:2:t
        aformat=s16p,aphaser=type=s:delay=1
        aformat=s32,aphaser
        aformat=flt,aphaser
        aformat=dblp,aphaser
        adelay=100|50
        adelay=50|0.01s|300S:all=1
        adelay=delays=30:all=1:enable=gt(t\,0.3)
        aformat=u8p,adelay=10|0|20
        adelay
        """;

    internal const string EffectsList = """
        crossfeed=block_size=1000
        crossfeed=block_size=333:enable=gt(t\,0.1)
        acrusher
        acrusher=bits=4.5:mode=log:mix=0.2:samples=10:lfo=1:dc=2:aa=0.9:lforate=3
        acrusher=bits=6:mode=lin:samples=3.5:enable=gt(t\,0.2):mix=1
        adecorrelate=seed=5
        adecorrelate=stages=12:seed=99:enable=gt(t\,0.2)
        adenorm
        adenorm=level=-95:type=ac
        aformat=dblp,adenorm=level=-95:type=square
        aformat=fltp,adenorm=level=-95:type=pulse
        aemphasis
        aemphasis=type=riaa:mode=production
        aemphasis=type=75kf:mode=reproduction:level_in=2
        aemphasis=type=50kf:mode=production
        aemphasis=type=col
        aemphasis=type=bsi:mode=production
        aemphasis=type=75fm
        aexciter
        aexciter=drive=3:blend=-5:freq=2000:ceil=12000:amount=4:listen=1
        aexciter=drive=10:enable=gt(t\,0.2)
        apulsator
        apulsator=mode=triangle:timing=hz:hz=4:width=0.3:offset_l=0.2
        apulsator=mode=square:timing=ms:ms=100:amount=0.5
        apulsator=mode=sawup
        apulsator=mode=sawdown:width=1.5
        asoftclip
        asoftclip=type=hard:threshold=0.3
        asoftclip=type=atan:threshold=0.3:output=1.5:param=2
        asoftclip=type=cubic:threshold=0.5
        asoftclip=type=exp:threshold=0.4
        asoftclip=type=alg:threshold=0.3:param=0.5
        asoftclip=type=quintic:threshold=0.3
        asoftclip=type=sin:threshold=0.3:oversample=4
        asoftclip=type=erf:threshold=0.3
        aformat=dblp,asoftclip=type=erf:threshold=0.1:oversample=3
        aformat=dblp,asoftclip=type=tanh:threshold=0.1:oversample=64
        aformat=dblp,asoftclip=type=exp:threshold=0.1
        aformat=dblp,asoftclip=type=cubic:threshold=0.6
        earwax
        aformat=channel_layouts=stereo,channelmap=1|0
        aformat=channel_layouts=stereo,channelmap=FR-FL|FL-FR
        aformat=channel_layouts=stereo,channelmap=1-FC:channel_layout=mono
        aformat=channel_layouts=5.1,channelmap=5-0|4-1|3-2|2-3|1-4|0-5:5.1
        channelmap=channel_layout=mono
        channelmap=0|0|0|0|0|0|0|0|0|0
        aformat=channel_layouts=stereo,channelsplit[a][b];[b][a]amerge
        aformat=channel_layouts=5.1,channelsplit=5.1[a][b][c][d][e][f];[a]anullsink;[c]anullsink;[d]anullsink;[e]anullsink;[f][b]join
        aformat=channel_layouts=5.1,channelsplit=channel_layout=5.1:channels=FC
        asplit[a][b];[a]asetnsamples=300[c];[c][b]amerge
        asplit[a][b];[a][b]amerge=layout_mode=reset
        asplit[a][b];[a][b]amerge=layout_mode=normal
        asplit=3[a][b][c];[a]asetnsamples=100[d];[d][b][c]amerge=inputs=3
        asplit[a][b];[b]asetnsamples=300[d];[a][d]join=map=0.0-FR|1.0-FL
        asplit[a][b];[b]atrim=end=0.2[d];[a][d]join=map=0.0-FR
        asplit[a][b];[a][b]join=channel_layout=mono:map=1.0-FC
        apad=pad_len=5000
        apad=whole_len=50000:packet_size=1000
        apad=pad_dur=0.1
        apad=whole_dur=1
        apad=whole_dur=0.1
        apad,atrim=end=1.5
        asetnsamples=1000
        asetnsamples=n=333:p=0
        asetnsamples=n=100000
        asetnsamples=n=500:enable=gt(t\,0.2)
        aformat=u8p,asetnsamples=n=3000
        asetrate=22050
        asettb=1/1000,asetrate=22050
        silenceremove=start_periods=1:start_threshold=0.05
        silenceremove=start_periods=2:start_duration=0.01:start_threshold=0.2:start_silence=0.05:start_mode=all
        silenceremove=stop_periods=-1:stop_threshold=0.2:detection=peak:window=0.001
        silenceremove=stop_periods=1:stop_duration=0.02:stop_threshold=0.3:detection=avg:window=0:stop_silence=0.01:timestamp=copy
        silenceremove=start_periods=1:stop_periods=-1:start_threshold=0.3:stop_threshold=0.3:detection=median:window=0.002:stop_silence=0.002
        silenceremove=start_periods=1:stop_periods=-1:start_threshold=0.3:stop_threshold=0.3:detection=ptp:window=0.002:stop_silence=0.002:stop_mode=any
        aformat=dbl,silenceremove=start_periods=1:stop_periods=3:start_threshold=0.3:stop_threshold=0.3:detection=dev:window=0.004:start_silence=0.002
        aformat=flt,silenceremove=start_periods=1:stop_periods=-1:start_threshold=0.3:stop_threshold=0.3:enable=lt(t\,0.2)
        """;

    internal const string StereoList = """
        haas
        haas=middle_source=left:middle_phase=1:left_delay=10:right_delay=0:side_gain=0.5
        haas=middle_source=side:left_balance=0.3:right_phase=0:level_in=2:level_out=0.3
        haas=middle_source=right:right_delay=40
        stereotools
        stereotools=balance_in=0.3:balance_out=-0.4:softclip=1:sclevel=3:phase=70:base=-0.4
        stereotools=mode=1:mutel=1:phaser=1:delay=3
        stereotools=mode=2:sbal=0.3:mpan=-0.4:delay=-20:bmode_in=1:balance_in=-0.7
        stereotools=mode=3:bmode_out=2:balance_out=0.7
        stereotools=mode=4:bmode_out=2:balance_out=-0.7:base=0.6
        stereotools=mode=5
        stereotools=mode=6:slev=0.3:enable=gt(t\,0.1)
        stereotools=mode=7:mlev=2
        stereotools=mode=8:sbal=-0.3
        stereotools=mode=9
        stereotools=mode=10
        stereowiden
        stereowiden=delay=1:feedback=0.9:crossfeed=0.8:drymix=0.1:enable=gt(t\,0.1)
        virtualbass
        virtualbass=cutoff=400:strength=0.7
        crystalizer
        crystalizer=i=-5
        crystalizer=i=7:c=0:enable=gt(t\,0.1)
        aformat=dblp,crystalizer=i=-1.5:c=0
        aformat=dbl,crystalizer=i=-1.5
        aformat=flt,crystalizer=i=9.5
        compensationdelay
        compensationdelay=mm=3:cm=20:m=2:dry=0.4:wet=0.7:temp=-30
        compensationdelay=m=100:temp=-50:enable=gt(t\,0.1)
        asubboost
        asubboost=dry=0.6:wet=0.8:boost=6:decay=0.4:feedback=0.5:cutoff=200:slope=0.7:delay=60:channels=FR+LFE
        asubboost=enable=gt(t\,0.1)
        asubcut
        asubcut=cutoff=100:order=3:level=0.5
        aformat=dblp,asubcut=cutoff=33:order=20
        asupercut
        asupercut=order=5:level=0.5
        aformat=dblp,asupercut=order=20
        aresample=96000,asupercut=order=7
        asuperpass
        asuperpass=centerf=300:order=12:qfactor=3:level=2:enable=gt(t\,0.1)
        aformat=dblp,asuperpass=centerf=300:order=20:qfactor=0.7
        asuperstop
        asuperstop=centerf=2000:order=8:qfactor=40
        aformat=dblp,asuperstop=centerf=30:order=6:qfactor=0.5
        deesser
        deesser=i=0.7:m=0.9:f=0.1
        deesser=i=1:s=e:enable=gt(t\,0.1)
        deesser=s=i
        speechnorm
        speechnorm=e=10:c=5:t=0.2:r=0.01:f=0.02
        speechnorm=e=10:c=5:t=0.2:r=0.01:f=0.02:l=1
        aformat=dblp,speechnorm=e=20:c=5:t=0.5:r=0.1:f=0.2:l=1:m=0.4
        aformat=dblp,speechnorm=e=20:c=5:t=0.5:r=0.1:f=0.2:i=1:m=0.4:h=FR+FC
        speechnorm=e=5:p=0.5:enable=gt(t\,0.1)
        dynaudnorm
        dynaudnorm=f=20:g=5
        dynaudnorm=f=30:g=7:p=0.5:m=30:r=0.3:n=0:c=1
        dynaudnorm=f=30:g=3:n=0:s=3:b=1:t=0.2
        dynaudnorm=f=30:g=9:s=5:o=0.5:c=1
        dynaudnorm=f=30:g=9:h=FR|FC:v=if(gt(p\,0.3)\,p*0.8+ch*0.1\,p+t):n=0:enable=gt(t\,0.1)
        dynaudnorm=f=10:g=31:o=0.93
        speechnorm=h=c1|c2
        """;

    internal const string AdaptiveList = """
        mcompand
        mcompand=0.005\,0.1 6 -47/-40\,-34/-34\,-17/-33 100 | 0.003\,0.05 6 -47/-40\,-34/-34\,-17/-33 0
        mcompand=0.005\,0.1\,0.01\,0.3 6 -47/-40\,-34/-34\,-17/-33 1000 0.01 -20 5| 0.003\,0.05 6 -47/-40\,-34/-34\,-17/-33 3000 0.02
        anequalizer=c0 f=200 w=100 g=-10 t=1|c1 f=200 w=100 g=-10 t=1
        anequalizer=c0 f=200 w=100 g=5|c1 f=700 w=500 g=8 t=0|c0 f=1500 w=100 g=-3 t=2|c1 f=3000 w=1000 g=-12 t=2|c2 f=9000 w=1000 g=3 t=1|c0 f=0 w=100 g=7:enable=gt(t\,0.1)
        asplit[a][b];[a]adelay=2[c];[c][b]arls
        asplit[a][b];[a]adelay=2[c];[c][b]arls=order=5:out_mode=e:lambda=0.999:precision=double
        asplit[a][b];[a]adelay=2[c];[c][b]arls=order=20:out_mode=n:lambda=0.9:delta=0.1:enable=gt(t\,0.1)
        asplit[a][b];[a]adelay=2[c];[c][b]anlms
        asplit[a][b];[a]adelay=2[c];[c][b]anlms=order=27:mu=1.3:eps=0.1:leakage=0.0001:out_mode=n
        asplit[a][b];[a]adelay=2[c];[c][b]anlmf
        asplit[a][b];[a]adelay=2[c];[c][b]anlmf=order=33:mu=1.3:eps=0.1:leakage=0.0001:out_mode=e:precision=double
        asplit[a][b];[a]adelay=2[c];[c][b]anlmf=order=100:out_mode=d
        asplit[a][b];[a]adelay=2[c];[c][b]aap
        asplit[a][b];[a]adelay=2[c];[c][b]aap=order=10:projection=4:mu=0.3:delta=0.01:out_mode=e
        asplit[a][b];[a]adelay=2[c];[c][b]aap=order=33:projection=7:precision=double:out_mode=n:enable=gt(t\,0.1)
        afreqshift=shift=100
        afreqshift=shift=-333.3:level=0.5:order=3
        aformat=dblp,afreqshift=shift=1000:order=16:enable=gt(t\,0.1)
        aphaseshift
        aphaseshift=shift=0.3:order=5:level=0.7
        aformat=dblp,aphaseshift=shift=-0.7:order=14
        """;

    internal const string SeveralList = """
        aderivative
        aintegral
        aderivative=enable=lt(t\,0.1)
        aformat=s16p,aderivative
        aformat=s32p,aderivative
        aformat=dblp,aintegral
        atilt
        atilt=freq=300:slope=0.7:width=3000:order=9:level=0.6
        atilt=freq=300:slope=-0.7:order=2:enable=gt(t\,0.1)
        asplit[a][b];[b]volume=0.7,adelay=3|2[c];[a][c]amultiply
        asplit[a][b];[b]volume=0.7,aformat=dbl[c];[a][c]amultiply
        asplit[a][b];[b]lowpass=1000[c];[a][c]asdr
        asplit[a][b];[b]lowpass=1000[c];[a][c]asisdr
        asplit[a][b];[b]lowpass=1000[c];[a][c]apsnr=enable=gt(t\,0.1)
        asplit[a][b];[a][b]apsnr
        aformat=dblp,asplit[a][b];[b]lowpass=1000[c];[a][c]asdr=enable=gt(t\,0.1)
        asplit[a][b];[b]lowpass=1000[c];[a][c]axcorrelate
        asplit[a][b];[b]adelay=10[c];[a][c]axcorrelate=100:slow
        asplit[a][b];[b]adelay=10[c];[a][c]axcorrelate=300:fast
        aformat=dblp,asplit[a][b];[b]lowpass=1000[c];[a][c]axcorrelate=2000:best
        aformat=dblp,asplit[a][b];[b]lowpass=1000[c];[a][c]axcorrelate=60:slow
        acrossover[a][b];[a]volume=0.5[c];[b][c]amerge
        acrossover=split=300 1500|4000:order=8th:level=0.7:gain=2 -3dB|0.5dBx 0.1[a][b][c][d];[a][b][c][d]amix=4
        acrossover=split=300 1500|4000:order=2nd[a][b][c][d];[a][b][c][d]amix=4
        acrossover=split=300 1500|3000:order=20th:precision=double[a][b][c][d];[a][b][c][d]amix=4
        acrossover=split=300 1500|3000:order=6th[a][b][c][d];[b]anullsink;[a][c][d]amix=3
        aeval=val(ch)/2|-val(0):c=same
        aeval=val(0)-val(1)|sin(2*PI*t*440)*0.5|n/100000
        aeval=val(ch)*nb_in_channels/nb_out_channels|val(7)*s/50000:c=5.1
        aeval=val(ch)+val(-1)|0.1
        asplit[a][b];[a][b]acrossfade=ns=1000
        asplit[a][b];[a][b]acrossfade=ns=1000:o=0:c1=log:c2=cub
        asplit[a][b];[a][b]acrossfade=d=3:c1=exp:c2=nofade
        asplit[a][b];[a][b]acrossfade=d=3:c1=qsin:o=0
        asplit=3[a][b][c];[a][b][c]acrossfade=n=3:ns=2000:c1=ipar:c2=par
        aformat=s16p,asplit=3[a][b][c];[a][b][c]acrossfade=n=3:ns=2000:c1=losi:c2=sinc
        aformat=dbl,asplit=4[a][b][c][d];[b]atrim=0:0.03[x];[a][x][c][d]acrossfade=n=4:ns=1500:c1=losi:c2=sinc
        """;

    internal const string RepairList = """
        adeclick
        adeclick=w=20:o=50:a=5:t=1.2:b=10:m=s
        adeclick=w=10:o=95:a=1:t=1:m=a:enable=gt(t\,0.1)
        adeclip
        adeclip=w=30:o=60:t=1:n=500:m=s
        volume=4,atrim=end_sample=6000,adeclip=t=2:n=300:enable=between(t\,0.05\,0.1)
        aresample=44100,aformat=s16,hdcd
        aresample=48000,aformat=s32,hdcd=bits_per_sample=20:force_pe=1
        aresample=48000,aformat=s16p|s32p,hdcd=process_stereo=0:force_pe=1:analyze_mode=pe
        hdcd
        anlmdn
        anlmdn=s=0.01:p=0.001:r=0.003:o=n
        anlmdn=s=0.001:p=0.0013:r=0.0037:o=o:m=20:enable=lt(t\,0.2)
        anlmdn=s=100:p=0.0013:r=0.0037:o=i:m=2
        @[0:a]atrim=end_sample=6400,asplit[a][b];[b]atrim=end_sample=3000[c];[a][c]afir=precision=double:irfmt=input:irnorm=2
        @[0:a]atrim=end_sample=6400,asplit[a][b];[b]atrim=end_sample=300,aformat=cl=mono[c];[a][c]afir=precision=double:minp=16:maxp=64:dry=0.5:wet=0.7
        @[0:a]asplit[a][b];[b]atrim=end_sample=1000,aformat=cl=mono[c];[a][c]afir=precision=double:minp=4:maxp=8:irnorm=0:irgain=0.8:length=0.5:enable=between(t\,0.05\,0.15)
        @[0:a]asplit[a][b];[b]atrim=end_sample=1000,aformat=cl=mono[c];[a][c]afir=precision=double:minp=2:maxp=64:irnorm=-1:irlink=0
        @[0:a]asplit=3[a][b][c];[b]atrim=end_sample=2500,aformat=cl=mono[d];[c]atrim=end_sample=700,aformat=cl=mono[e];[a][d][e]afir=precision=double:nbirs=2:ir=1:minp=256:maxp=1024:irload=1
        @[0:a]asplit=3[a][b][c];[b]atrim=end_sample=300[x];[c]atrim=start_sample=500:end_sample=600[y];[a][x][y]headphone=FL|FR:type=time
        @[0:a]asplit=2[a][b];[b]atrim=end_sample=1300,aformat=cl=octagonal[x];[a]aformat=cl=3.1[A];[A][x]headphone=FL|FC|LFE|FR:hrir=multich:lfe=5:type=time
        """;

    internal const string HdcdList = """
        hdcd
        hdcd=process_stereo=0
        hdcd=analyze_mode=lle
        hdcd=analyze_mode=pe:force_pe=1
        hdcd=analyze_mode=cdt
        hdcd=analyze_mode=tgm:cdt_ms=100
        hdcd=analyze_mode=lle:process_stereo=0
        """;

    internal const string SourceList = """
        aevalsrc=0.1*sin(2*PI*(360-2.5/2)*t)|0.1*sin(2*PI*(360+2.5/2)*t):c=stereo:d=0.3
        aevalsrc=random(0)*0.1|n/20000|0.3:s=8k:n=700:d=0.71
        """;
}
