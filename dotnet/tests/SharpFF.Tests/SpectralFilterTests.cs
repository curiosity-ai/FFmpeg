using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

/// <summary>Audio filters where the C assembly rounds differently from the C code: byte for byte against C with -cpuflags 0.</summary>
public class SpectralFilterTests
{
    [Fact] public void Spectral() => Run(SpectralList, static l => Audio(l, true));
    [Fact] public void Windows() => Run(WindowList, static l => Same(FilterTests.Stereo, l, PcmOut, true));
    [Fact] public void Equalizers() => Run(EqualizerList, static l => Audio(l, true));
    [Fact] public void Spatial() => Run(SpatialList, static l => Audio(l, true));
    [Fact] public void Sources() => Run(SourceList, static l => Same("", l, PcmOut, true));

    /// <summary>The port against C with its assembly: at least as close as C without assembly (less 1 dB), or better than 140 dB.</summary>
    [Fact]
    public void Margins() => Run(MarginList, static l =>
    {
        double port = Snr(FilterTests.Stereo, l, false), self = Snr(FilterTests.Stereo, l, true);
        Assert.True(port >= Math.Min(self - 1, 140), $"port {port:F1} dB, C against itself {self:F1} dB");
    });

    /// <summary>arnndn sums in another order than C, which leaves it to the compiler and dsp code.</summary>
    [Fact]
    public void Denoise()
    {
        string dir = Directory.CreateTempSubdirectory("rnnn").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a"), RnnModel(1, 24, 60, 0));
            File.WriteAllText(Path.Combine(dir, "b"), RnnModel(2, 17, 20, 2));
            Run(DenoiseList, l =>
            {
                double port = Snr(FilterTests.Stereo, l.Replace("@", dir + "/"), false);
                Assert.True(port >= 120, $"{port:F1} dB");
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Damaged models load or raise <see cref="SharpFF.Util.SharpFFException"/>.</summary>
    [Fact]
    public void MalformedModels()
    {
        string path = Path.GetTempFileName(), model = RnnModel(3, 5, 60, 0);
        var r = new Random(4);
        try
        {
            for (int i = 0; i < 200; i++)
            {
                var s = new System.Text.StringBuilder(model);
                for (int k = r.Next(1, 4); k > 0; k--)
                {
                    int at = r.Next(r.Next(2) == 0 ? 60 : s.Length);
                    if (r.Next(3) == 0) s.Remove(at, r.Next(1, s.Length - at + 1));
                    else if (at < s.Length) s[at] = "0 19-\nx"[r.Next(7)];
                    if (s.Length < 60) break;
                }
                File.WriteAllText(path, s.ToString());
                using var g = new Filter.FilterGraph();
                try
                {
                    g.Parse("sine=d=0.1:r=48000,arnndn=m=" + path);
                    var o = g.AddOutput(g.OpenOutputs[0].Filter, g.OpenOutputs[0].Pad);
                    g.Configure();
                    using var f = new Util.Frame();
                    while (o.Pull(f)) f.Unref();
                }
                catch (Util.SharpFFException) { }
            }
        }
        finally { File.Delete(path); }
    }

    /// <summary>A model with random weights.</summary>
    private static string RnnModel(int seed, int neurons, int range, int activation)
    {
        var r = new Random(seed);
        var s = new System.Text.StringBuilder("rnnoise-nu model file version 1\n");
        void Values(int n)
        {
            for (int i = 0; i < n; i++) s.Append(r.Next(-range, range + 1)).Append(' ');
            s.Append('\n');
        }
        void Layer(int inputs, int n, int act, bool gru)
        {
            s.Append($"{inputs} {n} {act}\n");
            Values(inputs * n * (gru ? 3 : 1));
            if (gru) Values(n * n * 3);
            Values(gru ? 3 * n : n);
        }
        int vad = neurons, noise = 2 * neurons, denoise = 3 * neurons;
        Layer(42, neurons, activation, false);
        Layer(neurons, vad, activation, true);
        Layer(neurons + vad + 42, noise, 2, true);
        Layer(vad + noise + 42, denoise, 0, true);
        Layer(denoise, 22, 1, false);
        Layer(vad, 1, 1, false);
        return s.ToString();
    }

    internal const string SpectralList = """
        dialoguenhance
        aformat=dblp,dialoguenhance=original=0:enhance=2:voice=16:enable=gt(t\,0.1)
        asetrate=96000,dialoguenhance=voice=20
        adrc
        adrc=transfer=if(lt(p\,-30)\,p\,-30+(p+30)/3)-10+ch+0.0001*f:attack=5:release=20:channels=FL
        adrc=transfer=if(lt(p\,-50)\,p+5\,p-t*20+sn/sr):enable=lt(t\,0.2)
        apsyclip
        apsyclip=level_in=4:clip=0.3:diff=1
        apsyclip=level_in=8:clip=0.2:adaptive=1:iterations=20:level=1:enable=gt(t\,0.1)
        asetrate=96000,apsyclip=clip=0.1:level_out=2
        afftfilt
        afftfilt=real='hypot(re\,im)*sin(0)':imag='hypot(re\,im)*cos(0)':win_size=512:overlap=0.75
        afftfilt=real='re*(1-clip((b/nb)*b\,0\,1))|im+pts/sr':imag='im*(1-clip((b/nb)*b\,0\,1))|re':win_size=1024:win_func=blackman:overlap=1
        afftfilt=real='real(b+3\,ch)':imag='imag(b+3\,ch)':win_size=1024:enable=gt(t\,0.2):win_func=kaiser
        aformat=dblp,afftdn
        aformat=dblp,afftdn=nr=30:nf=-30:nt=v:tn=1:ad=0.8:gs=3
        aformat=dblp,afftdn=nr=30:nf=-20:nt=s:tr=1:om=n:bm=3:tn=1:nl=max:fo=0.5
        aformat=dblp,afftdn=nt=c:bn=1 2|3 4 -5 6 7:enable=gt(t\,0.1):tn=1:nl=average
        aformat=dblp,afftdn=sn=start:om=i
        afftdn
        afftdn=nr=30:nf=-30:nt=v:tn=1:ad=0.8:gs=3
        """;

    internal const string WindowList = """
        afftfilt=win_size=2048:win_func=rect:overlap=0.8
        afftfilt=win_size=2048:win_func=bartlett:overlap=0.8
        afftfilt=win_size=2048:win_func=hann:overlap=0.8
        afftfilt=win_size=2048:win_func=hamming:overlap=0.8
        afftfilt=win_size=2048:win_func=blackman:overlap=0.8
        afftfilt=win_size=2048:win_func=welch:overlap=0.8
        afftfilt=win_size=2048:win_func=bharris:overlap=0.8
        afftfilt=win_size=2048:win_func=bnuttall:overlap=0.8
        afftfilt=win_size=2048:win_func=sine:overlap=0.8
        afftfilt=win_size=2048:win_func=bhann:overlap=0.8
        afftfilt=win_size=2048:win_func=lanczos:overlap=0.8
        afftfilt=win_size=2048:win_func=gauss:overlap=0.8
        afftfilt=win_size=2048:win_func=tukey:overlap=0.8
        afftfilt=win_size=2048:win_func=dolph:overlap=0.8
        afftfilt=win_size=2048:win_func=cauchy:overlap=0.8
        afftfilt=win_size=2048:win_func=parzen:overlap=0.8
        afftfilt=win_size=2048:win_func=poisson:overlap=0.8
        afftfilt=win_size=2048:win_func=bohman:overlap=0.8
        afftfilt=win_size=2048:win_func=kaiser:overlap=0.8
        """;

    internal const string EqualizerList = """
        firequalizer
        firequalizer=gain='if(lt(f\,1000)\,0\,-INF)':wfunc=blackman
        firequalizer=gain_entry='entry(0\,0);entry(400\,-4);entry(1000\,-6);entry(2000\,0)':fixed=1:zero_phase=1
        firequalizer=gain=cubic_interpolate(f):gain_entry='entry(100\,0);entry(400\,-4);entry(1000\,-6);entry(2000\,3)':multi=1:accuracy=20
        firequalizer=gain=-ch*f/1000:multi=1:min_phase=1:delay=0.005
        firequalizer=gain=-f/8000:scale=linlog:fft2=1:delay=0.02:wfunc=tukey
        firequalizer=gain=1-f/sr:scale=linlin:wfunc=nuttall:delay=0
        aiir
        aiir=k=1:z=7.957584807809675810E-1 -2.575128568908332300 3.674839853930788710 -2.57512875289799137 7.957586296317130880E-1:p=1 -2.86950072432325953 3.63022088054647218 -2.28075678147272232 6.361362326477423500E-1:f=tf:r=d
        aiir=k=0.7:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i:f=zp:r=s:e=flt
        aiir=k=0.7|0.5:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i:f=zp:r=p:e=dbl:mix=0.6
        aiir=k=7:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i:f=zp:r=p:e=i16:n=0
        aiir=k=9:z=0.93-0.2i 0.93+0.2i -0.5+0.1i -0.5-0.1i:p=0.9+0.1i 0.9-0.1i 0.3+0.2i 0.3-0.2i:f=zp:r=d:e=i32:n=0:dry=0.9:wet=0.8
        aiir=z=1 0.3 0.2:p=1 0.7 0.5 1:f=sf:r=d:e=i16
        aiir=z=0.5 0.3 0.2:p=0.1 0.3 0.5 0.6:f=ll:r=d:e=flt
        aiir=z=0.9+0.5r 0.9-0.5r|0.8+0.5r 0.8-0.5r:p=0.7+0.2r 0.7-0.2r:f=pr:r=s
        aiir=z=0.9+30d 0.9-30d:p=0.7+20d 0.7-20d:f=pd:r=s
        aiir=z=-0.5+0.3i -0.5-0.3i:p=-0.2+0.2i -0.2-0.2i:f=sp:r=s:e=i32
        @[0:a]atrim=end_sample=6400,asplit[a][b];[b]atrim=end_sample=3000[c];[a][c]afir=irfmt=input:irnorm=2
        @[0:a]atrim=end_sample=6400,asplit[a][b];[b]atrim=end_sample=300,aformat=cl=mono[c];[a][c]afir=minp=16:maxp=64:dry=0.5:wet=0.7
        @[0:a]asplit[a][b];[b]atrim=end_sample=1000,aformat=cl=mono[c];[a][c]afir=minp=4:maxp=8:irnorm=0:irgain=0.8:length=0.5:enable=between(t\,0.05\,0.15)
        @[0:a]asplit[a][b];[b]atrim=end_sample=1000,aformat=cl=mono[c];[a][c]afir=minp=2:maxp=64:irnorm=-1:irlink=0
        @[0:a]asplit=3[a][b][c];[b]atrim=end_sample=2500,aformat=cl=mono[d];[c]atrim=end_sample=700,aformat=cl=mono[e];[a][d][e]afir=nbirs=2:ir=1:minp=256:maxp=1024:irload=1
        superequalizer
        superequalizer=1b=10:2b=10:3b=1:4b=5:5b=7:6b=5:7b=2:8b=3:9b=4:10b=5:11b=6:12b=7:13b=8:14b=8:15b=9:16b=9:17b=10:18b=10
        """;

    internal const string SpatialList = """
        afwtdn
        afwtdn=sigma=0.1:levels=4:wavet=sym2:samples=600
        afwtdn=wavet=rbior68:profile=1:samples=4096
        afwtdn=wavet=deb10:adaptive=1:samples=2048:softness=3
        afwtdn=wavet=coif5:percent=40:sigma=0.3:samples=3000:levels=12
        afwtdn=wavet=bl3:sigma=0.02:samples=1000:levels=1
        afwtdn=wavet=sym10:sigma=0.2:samples=1234:levels=2:enable=lt(t\,0.1)
        surround
        surround=7.1:angle=60:focus=0.4:smooth=0.3:lfe_mode=sub
        surround=6.1:angle=200:focus=-0.4:allx=2:win_size=2048:win_func=hamming
        surround=5.1:win_size=1500
        surround=7.1:win_size=1200:overlap=0.7
        surround=5.0:win_size=8020:win_func=hamming
        surround=mono:lfe=0:overlap=0.75:level_in=2:fl_in=1.4:fc_out=1.3
        surround=7.0:overlap=1:win_func=blackman
        aformat=cl=2.1,surround=5.1:chl_in=2.1
        aformat=cl=3.0,surround=3.1:chl_in=3.0:ally=1.5:flx=3
        aformat=cl=5.0(side),surround=7.1:chl_in=5.0(side)
        aformat=cl=5.1(side),surround=7.1:chl_in=5.1(side):allx=0.7
        aformat=cl=5.1,surround=7.1:chl_in=5.1:ally=2
        @[0:a]asplit=3[a][b][c];[b]atrim=end_sample=300[x];[c]atrim=start_sample=500:end_sample=600[y];[a][x][y]headphone=FL|FR
        @[0:a]asplit=2[a][b];[b]atrim=end_sample=300,aformat=cl=5.1[x];[a]aformat=cl=3.0[A];[A][x]headphone=FL|FC|FR:hrir=multich:size=1500:gain=6
        @[0:a]asplit=2[a][b];[b]atrim=end_sample=1300,aformat=cl=octagonal[x];[a]aformat=cl=3.1[A];[A][x]headphone=FL|FC|LFE|FR:hrir=multich:lfe=5
        """;

    internal const string SourceList = """
        afdelaysrc=delay=13.3
        afdelaysrc=d=7:r=22050:t=101:n=33:c=mono
        hilbert=t=2047
        hilbert=t=501:n=100:w=dolph
        sinc=lp=6000
        sinc=hp=300:lp=6000:phase=0
        sinc=hp=3000:lp=600:phase=30:att=55
        sinc=hp=300:phase=70:beta=7:lptaps=300
        sinc=hp=3000:lp=9000:phase=100:round=1:att=170
        sinc=hptaps=501:hp=4000:r=48000:att=41
        sinc
        afirsrc
        afirsrc=t=512:f=0 0.3 0.4 1:m=1 0.2 1 0.1:p=0 1 0.5 0:w=kaiser
        afirsrc=t=65535:f=0 0.5 1:m=1 0 1:r=8000:n=5000
        afireqsrc=p=beats
        afireqsrc=p=r&b:t=1024:h=linear:i=cubic
        afireqsrc=p=custom:g=0 3 -7:b=100 1000 9000:i=cubic:t=2048
        anoisesrc=d=0.3:s=7
        anoisesrc=d=0.3:s=7:c=pink:a=0.5
        anoisesrc=d=0.3:s=7:c=brown:r=22050
        anoisesrc=d=0.3:s=4294967295:c=blue:n=100
        anoisesrc=d=0.3:s=7:c=violet
        anoisesrc=d=0.3:s=7:c=velvet:density=0.3:a=0.7
        """;

    internal const string DenoiseList = """
        atrim=end_sample=4800,asetrate=48000,arnndn=m=@a
        atrim=end_sample=4800,asetrate=48000,arnndn=m=@b:mix=0.4
        atrim=end_sample=4800,asetrate=48000,arnndn=m=@b:mix=-0.5:enable=gt(t\,0.05)
        """;

    internal const string MarginList = """
        superequalizer=3b=10:9b=4
        afftdn
        afftdn=nr=30:nf=-30:nt=v:tn=1:ad=0.8:gs=3
        dialoguenhance
        adrc
        apsyclip=level_in=4:clip=0.3
        afftfilt=real='re*0.5':imag='im'
        firequalizer=gain_entry='entry(0\,0);entry(400\,-4);entry(1000\,-6);entry(2000\,0)'
        afwtdn
        surround
        surround=7.1:angle=60:focus=0.4:smooth=0.3:lfe_mode=sub
        """;
}
