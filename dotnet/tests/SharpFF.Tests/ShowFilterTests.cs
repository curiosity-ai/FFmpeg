using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

/// <summary>Filters that turn sound into pictures.</summary>
public class ShowFilterTests
{
    [Fact] public void Scopes() => Run(ScopeList, static l => Video(l));
    [Fact] public void Waves() => Run(WaveList, static l => Video(l, true));
    [Fact] public void Spectrum() => Run(SpectrumList, static l => Video(l, true));
    [Fact] public void Wavelets() => Run(WaveletList, static l => Video(l, true));
    [Fact] public void Synthesis() => Run(SynthesisList, static l => Same(FilterTests.Stereo, l, "-c:a pcm_f32le -f framecrc", true));
    [Fact] public void Meters() => Run(MeterList, static l => Same(FilterTests.Stereo, l, "-f framecrc", true));

    /// <summary>showcqt has vector code of its own in both: at most one step per sample, and as close as C is to itself.</summary>
    [Fact]
    public void ConstantQ() => Run(ConstantQList, static l =>
    {
        const string o = "-f rawvideo";
        byte[] c = C(FilterTests.Stereo, l, o, false), n = Port(FilterTests.Stereo, l, o);
        Assert.Equal(c.Length, n.Length);
        long error = 0;
        for (int i = 0; i < c.Length; i++)
        {
            int d = c[i] - n[i];
            Assert.InRange(d, -1, 1);
            error += d * d;
        }
        Assert.True(error <= c.Length * 0.006, $"{error} of {c.Length} samples differ"); // 70 dB; C against itself: 71.4 dB at worst
    });

    [Fact]
    public void AvSync() => Run(AvSyncList, static l => Same("", l, "-c:a pcm_s32le -f framecrc"));

    private static void Video(string l, bool scalar = false)
    {
        Same(FilterTests.Stereo, l, "-f framecrc", scalar);
        if (l.Length % 3 == 0 && !l.Contains("mode=separate")) Same(Surround, l, "-f framecrc", scalar);
    }

    internal const string ScopeList = """
        @[0:a]a3dscope=s=320x240
        @[0:a]a3dscope=s=200x100:r=60:fov=60:roll=20:pitch=-30:yaw=70:xzoom=2:yzoom=0.5:zzoom=1.5:xpos=1:ypos=-0.5:zpos=0.3:length=60
        @[0:a]abitscope
        @[0:a]abitscope=m=trace:colors=red|0x11223344:s=300x20:r=50
        @[0:a]aformat=dblp,abitscope=s=500x300
        @[0:a]aformat=u8p,abitscope=m=trace
        @[0:a]aformat=s64p,abitscope=m=trace:s=700x90
        @[0:a]ahistogram=s=320x240
        @[0:a]ahistogram=s=321x200:dmode=separate:scale=rlog:acount=5:slide=scroll:hmode=sign:r=60
        @[0:a]ahistogram=s=100x50:scale=sqrt:ascale=lin:acount=-1:rheight=0
        @[0:a]ahistogram=s=101x50:scale=cbrt:ascale=lin:rheight=1:hmode=sign:r=60
        @[0:a]ahistogram=s=101x50:scale=lin:dmode=separate:r=60:rheight=0.5
        @[0:a]avectorscope
        @[0:a]avectorscope=mode=lissajous_xy:s=200x150:zoom=0:draw=line:scale=log:swap=0:rf=0:gf=0:bf=0
        @[0:a]avectorscope=mode=polar:s=201x150:zoom=3:draw=aaline:scale=sqrt:mirror=x:r=60
        @[0:a]avectorscope=mode=polar:zoom=0.5:draw=line:scale=cbrt:mirror=xy:rf=255:gf=255:bf=255:ac=10
        @[0:a]showvolume
        @[0:a]showvolume=o=v:ds=log:dm=0.1:p=0.5:m=r:r=60:f=0
        @[0:a]showvolume=dm=0.05:p=0.3:h=37:w=99:s=3:b=5:f=0.5:ds=log:c=if(gt(PEAK\,0.5)\,0xff00ff00\,VOLUME*-5+0x80000000+CHANNEL*50)
        @[0:a]showvolume=h=8:o=v:s=2:f=1:v=0:t=0
        """;

    internal const string WaveList = """
        @[0:a]showwaves
        @[0:a]showwaves=mode=line:scale=log:split_channels=1:s=300x101:colors=red|0x11223344
        @[0:a]showwaves=mode=p2p:scale=sqrt:draw=full:s=300x101:r=50
        @[0:a]showwaves=mode=cline:scale=cbrt:n=7/3:s=200x50
        @[0:a]showwaves=mode=p2p:n=40:s=200x51:draw=scale
        @[0:a]showwaves=mode=point:n=40:s=200x51:draw=full:scale=log:split_channels=1
        @[0:a]showwaves=mode=line:s=200x51,format=gray
        @[0:a]showwaves=mode=p2p:s=200x51:n=20:split_channels=1,format=gray
        @[0:a]showwaves=mode=cline:s=200x50:n=20:draw=full,format=gray
        @[0:a]showwavespic
        @[0:a]showwavespic=s=133x51:split_channels=1:scale=log:filter=peak:draw=full
        @[0:a]showwavespic=s=133x51:scale=sqrt:filter=peak,format=gray
        @[0:a]showwavespic=s=133x51:scale=cbrt
        @[0:a]showfreqs
        @[0:a]showfreqs=mode=line:ascale=sqrt:fscale=log:win_size=512:s=300x100:averaging=3
        @[0:a]showfreqs=mode=dot:ascale=cbrt:fscale=rlog:win_size=1024:s=300x100:overlap=0.7:averaging=0:cmode=separate
        @[0:a]showfreqs=mode=bar:ascale=lin:s=301x101:data=phase:cmode=separate:win_func=flattop:channels=FL
        @[0:a]showfreqs=mode=line:ascale=lin:s=301x101:data=delay:colors=white|0x80:averaging=8:win_size=4096
        @[0:a]showfreqs=mode=line:s=301x101:minamp=1e-20:r=10
        @[0:a]showspatial
        @[0:a]showspatial=s=100x91:win_size=1024:win_func=blackman:r=50
        @[0:a]showspatial=s=100x91:win_size=16384:r=60
        """;

    internal const string SpectrumList = """
        @[0:a]showspectrum=s=200x256
        @[0:a]showspectrum=s=200x256:slide=scroll:mode=separate:color=intensity:scale=log:overlap=0.6:win_func=hamming
        @[0:a]showspectrum=s=100x64:slide=rscroll:color=rainbow:scale=cbrt:fscale=log:overlap=1:legend=1:fps=30
        @[0:a]showspectrum=s=100x64:slide=lreplace:color=moreland:scale=4thrt:saturation=-2:rotation=0.3:gain=3
        @[0:a]showspectrum=s=100x64:slide=fullframe:color=nebulae:scale=5thrt:opacity=0.5,format=yuva444p
        @[0:a]showspectrum=s=256x50:slide=fullframe:orientation=horizontal:color=fire:scale=lin:fps=20
        @[0:a]showspectrum=s=256x50:slide=scroll:orientation=horizontal:color=fiery:mode=separate:legend=1:overlap=0.5
        @[0:a]showspectrum=s=256x50:slide=rscroll:orientation=horizontal:color=fruit:legend=1:limit=-20:drange=60:scale=log,format=yuva444p
        @[0:a]showspectrum=s=256x50:slide=lreplace:orientation=horizontal:color=cool:data=phase
        @[0:a]showspectrum=s=60x128:color=magma:data=uphase:rotation=0.7:scale=lin
        @[0:a]showspectrum=s=60x128:color=green:start=1000:stop=5000:scale=log
        @[0:a]showspectrum=s=60x256:color=viridis:start=100:stop=5000:mode=separate:fscale=log:legend=1
        @[0:a]showspectrumpic=s=300x256
        @[0:a]showspectrumpic=s=300x256:mode=separate:color=channel:fscale=log:scale=sqrt
        @[0:a]showspectrumpic=s=256x120:orientation=horizontal:color=plasma:start=500:stop=8000
        @[0:a]showspectrumpic=s=256x120:orientation=horizontal:mode=separate:color=channel:legend=0,format=yuva444p
        @[0:a]showspectrumpic=s=128x130:orientation=horizontal:mode=separate:color=cividis
        @[0:a]showspectrumpic=s=128x512:color=terrain:gain=5:rotation=-0.4:limit=10
        @[0:a]showspectrumpic=s=5000x64:legend=0
        @[0:a]aformat=fltp:cl=5.1,showspectrum=s=60x180:mode=separate
        @[0:a]aformat=fltp:cl=5.1,showspectrum=s=60x300:mode=separate:scale=lin
        @[0:a]showspectrum=s=60x135
        @[0:a]showspectrum=s=60x210:scale=log
        @[0:a]showspectrum=s=60x225:mode=separate:data=phase
        """;

    internal const string WaveletList = """
        @[0:a]atrim=end_sample=60000,showcwt=s=200x100
        @[0:a]atrim=end_sample=60000,showcwt=s=200x100:max=5000:min=200:scale=log:iscale=linear:mode=phase:direction=rl:slide=scroll:bar=0.3:pps=100
        @[0:a]atrim=end_sample=60000,showcwt=s=100x100:scale=bark:iscale=sqrt:mode=magphase:direction=ud:slide=scroll:bar=0.2:rate=auto
        @[0:a]atrim=end_sample=60000,showcwt=s=100x60:scale=mel:iscale=cbrt:mode=channel:direction=du:slide=frame:deviation=3:rate=50
        @[0:a]atrim=end_sample=60000,showcwt=s=100x60:scale=erbs:iscale=qdrt:mode=stereo:direction=lr:slide=frame:rotation=0.3:imin=0.1:imax=0.8
        @[0:a]atrim=end_sample=60000,showcwt=s=100x60:scale=sqrt:mode=stereo:direction=du:slide=replace:bar=1:logb=0.01
        @[0:a]atrim=end_sample=60000,showcwt=s=60x100:scale=cbrt:min=100:max=5000:deviation=0.1:slide=scroll:direction=lr,format=yuva444p
        @[0:a]atrim=end_sample=60000,showcwt=s=60x60:scale=qdrt:slide=scroll:direction=du:mode=channel:rotation=-0.5,format=yuva444p
        @[0:a]atrim=end_sample=60000,showcwt=s=60x60:scale=fm:slide=replace:direction=ud:pps=1000:bar=0.5
        @[0:a]atrim=end_sample=60000,showcwt=s=60x60:min=60:scale=log:slide=frame:direction=rl:pps=300:rate=10
        @[0:a]atrim=end_sample=60000,showcwt=s=60x60:slide=frame:direction=ud:pps=1024:rate=100
        """;

    internal const string ConstantQList = """
        @[0:a]atrim=end_sample=100000,showcqt=s=960x540
        @[0:a]atrim=end_sample=100000,showcqt=s=320x180:fps=30:count=2,format=yuv444p
        @[0:a]atrim=end_sample=100000,showcqt=s=1920x300:fps=10:count=1:fcount=1:bar_g=3:sono_g=1:cscheme=0.5|0.2|1|0|1|0.3,format=yuv422p
        @[0:a]atrim=end_sample=100000,showcqt=s=240x100:axis_h=16:bar_h=60:attack=0.1:tc=0.05:bar_t=0.3:csp=bt709:sono_g=2:bar_g=4,format=rgb24
        @[0:a]atrim=end_sample=100000,showcqt=s=240x100:basefreq=100:endfreq=4000:sono_h=0:bar_v=20*a_weighting(f):sono_v=bar_v*b_weighting(f)+c_weighting(f):sono_g=5.5,format=yuv420p
        @[0:a]atrim=end_sample=100000,showcqt=fullhd=0:bar_h=0:axis=0:fontcolor=r(1),format=yuv444p
        @[0:a]atrim=end_sample=100000,showcqt=s=240x100:bar_h=0:sono_h=80:fontcolor=r(0.5)+b(midi(f)/100),format=yuv422p
        """;

    internal const string SynthesisList = """
        @[0:a]asplit[a][b];[a]showspectrum=s=200x512:slide=fullframe:scale=log:color=channel:win_func=hann:overlap=0.5,format=gray[m];[b]showspectrum=s=200x512:slide=fullframe:data=phase:overlap=0.5:scale=lin,format=gray[p];[m][p]spectrumsynth=win_func=hann:sample_rate=48000
        @[0:a]asplit[a][b];[a]showspectrum=s=100x256:slide=scroll:overlap=0.75,format=gray16[m];[b]showspectrum=s=100x256:slide=scroll:data=phase:overlap=0.75:scale=lin,format=gray16[p];[m][p]spectrumsynth=overlap=0.75:channels=2:scale=lin:slide=scroll
        @[0:a]asplit[a][b];[a]showspectrum=s=256x100:orientation=horizontal:slide=rscroll:overlap=0.75,format=yuv444p16[m];[b]showspectrum=s=256x100:orientation=horizontal:slide=rscroll:data=phase:overlap=0.75:scale=lin,format=yuv444p16[p];[m][p]spectrumsynth=overlap=0.75:channels=2:scale=lin:slide=rscroll:orientation=horizontal
        @[0:a]asplit[a][b];[a]showspectrum=s=30x256,format=yuv444p[m];[b]showspectrum=s=30x256:data=phase:scale=lin,format=yuv444p[p];[m][p]spectrumsynth=channels=1:scale=lin:slide=replace
        """;

    internal const string MeterList = """
        @[0:a]aiir=response=1:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i[a][v];[a]anullsink;[v]null
        @[0:a]aiir=response=1:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i[a][v];[v]nullsink;[a]anull
        @[0:a]aiir=response=1:z=1 0.3 0.2:p=1 0.7 0.5:f=tf:r=d:size=300x200:channel=1:rate=10[a][v];[a]anullsink;[v]null
        @[0:a]aiir=response=1:z=1 0.3 0.2:p=1 0.7 0.5:f=tf:r=d:size=300x200:channel=1:rate=10[a][v];[v]nullsink;[a]anull
        @[0:a]aphasemeter=mpc=red[a][v];[a]anullsink;[v]null
        @[0:a]aphasemeter=mpc=red[a][v];[v]nullsink;[a]anull
        @[0:a]aphasemeter=r=100:s=200x7:rc=99:phasing=1:t=0.3:a=100:d=0.01[a][v];[a]anullsink;[v]null
        @[0:a]aphasemeter=r=100:s=200x7:rc=99:phasing=1:t=0.3:a=100:d=0.01[a][v];[v]nullsink;[a]anull
        @[0:a]ebur128=video=1[a][b];[b]anullsink;[a]null
        @[0:a]ebur128=video=1:meter=18:gauge=shortterm:scale=relative:target=-20:size=800x500[a][b];[b]anullsink;[a]null
        """;

    internal const string AvSyncList = """
        avsynctest=d=5[a][b];[b]nullsink;[a]anull
        avsynctest=d=5[a][b];[a]anullsink;[b]null
        avsynctest=d=9:s=201x100:fr=24000/1001:p=2:dl=3:c=1:a=0.31:sr=48000[a][b];[a]anullsink;[b]null
        avsynctest=d=9:s=201x100:fr=24000/1001:p=2:dl=3:c=1:a=0.31:sr=48000[a][b];[b]nullsink;[a]anull
        avsynctest=d=2:s=641x360:fr=5:p=1:c=1:fg=red:bg=blue@0.5:ag=0x123456[a][b];[a]anullsink;[b]null
        avsynctest=d=2:s=2x4[a][b];[a]anullsink;[b]null
        """;
}
