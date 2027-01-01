using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.GraphCompare;

namespace SharpFF.Tests;

[CollectionDefinition(nameof(FilterLogTests), DisableParallelization = true)]
public class FilterLogCollection;

/// <summary>Filters that report through the log. The sink is global, so nothing else runs meanwhile.</summary>
[Collection(nameof(FilterLogTests))]
public class FilterLogTests
{
    [Fact]
    public void Reports()
    {
        var bad = new List<string>();
        foreach (var l in LogList.Split('\n'))
            try { Assert.True(SameLog(FilterTests.Stereo, l) | SameLog(Surround, l) | SameLog(Mono32, l), "no log"); }
            catch (Exception e) { bad.Add($"{l}: {e.Message}"); }
        Assert.True(bad.Count == 0, string.Join("\n", bad.Take(20)));
    }


    [Fact]
    public void VideoReports()
    {
        string video = Reference.Media("filter_log.y4m", "-f lavfi -i testsrc2=s=192x112:r=25:d=0.8 -pix_fmt yuv420p");
        var bad = new List<string>();
        foreach (var l in VideoList.Split('\n'))
            try { Assert.True(SameLog(video, l), "no log"); }
            catch (Exception e) { bad.Add($"{l}: {e.Message}"); }
        Assert.True(bad.Count == 0, string.Join("\n", bad.Take(20)));
    }

    /// <summary>No file, no endless source and no damaged command time may do worse than an <see cref="Util.SharpFFException"/>.</summary>
    [Fact]
    public void MalformedGraphs()
    {
        var (sink, count) = (Util.Log.Sink, 2500);
        Util.Log.Sink = static (_, _) => { };
        try
        {
            Fuzz(AudioFilterTests.DynamicsList + "\n" + AudioFilterTests.EffectsList + "\n" + AudioFilterTests.StereoList + "\n" + AudioFilterTests.AdaptiveList + "\n" + AudioFilterTests.SeveralList, count);
            Fuzz(SpectralFilterTests.SpectralList + "\n" + SpectralFilterTests.EqualizerList + "\n" + SpectralFilterTests.SpatialList, count / 5);
            Fuzz(ShowFilterTests.ScopeList + "\n" + ShowFilterTests.WaveList + "\n" + ShowFilterTests.SpectrumList, count / 5);
            Fuzz(SharedFilterTests.AudioList + "\n" + SharedFilterTests.VideoList + "\n" + SharedFilterTests.SeveralList + "\n" + SharedFilterTests.CommandList + "\n" + LogList, count);
        }
        finally { Util.Log.Sink = sink; }
    }

    internal const string VideoList = """
        @split[x][y];[x]crop=64:112:0:0[a];[y]crop=64:112:64:0[b];[a][b]signature=nb_inputs=2:detectmode=full:th_d=60000:th_dc=300000:th_xh=300:th_it=0.3
        @split[x][y];[x]crop=64:112:0:0[a];[y]crop=64:112:64:0[b];[a][b]signature=nb_inputs=2:detectmode=full:th_d=60000:th_dc=300000:th_xh=300:th_it=0.5
        @split[x][y];[x]crop=64:112:0:0[a];[y]crop=64:112:64:0[b];[a][b]signature=nb_inputs=2:detectmode=full:th_d=60000:th_dc=300000:th_xh=300:th_it=0.9:th_di=10
        @split[x][y];[x]crop=64:112:0:0[a];[y]crop=64:112:64:0[b];[a][b]signature=nb_inputs=2:detectmode=full:th_d=60000:th_dc=300000:th_xh=300:th_it=1
        sendcmd=c=0.2 cropdetect limit 60,cropdetect=skip=0
        trim=end_frame=4,delogo=x=100+n*20:y=50:w=40:h=40
        trim=end_frame=2,setfield=tff,tinterlace=mode=interleave_top:flags=bypass_il
        trim=end_frame=2,setfield=tff,interlace
        tinterlace=merge:flags=vlpf
        setfield=prog,repeatfields
        split[a][b];[b]trim=start=0.3[c];[a][c]signature=nb_inputs=2:detectmode=full
        split[a][b];[a]loop=200:12,setpts=N[a];[b]loop=200:12,setpts=N,crop=iw-4:ih-2,scale=120:90[c];[a][c]signature=nb_inputs=2:detectmode=full
        split[a][b];[a]loop=200:12,setpts=N[a];[b]loop=200:12,setpts=N,trim=start_frame=30[c];[a][c]signature=nb_inputs=2:detectmode=fast
        split[a][b];[a]loop=200:12,setpts=N[a];[b]loop=200:12,setpts=2*N[c];[a][c]signature=nb_inputs=2:detectmode=full:th_di=20
        split[a][b];[b]hue=s=0,negate[c];[a][c]signature=nb_inputs=2:detectmode=full
        colordetect
        vfrdet
        telecine
        blockdetect
        blurdetect
        showinfo
        showinfo=checksum=0
        cropdetect
        cropdetect=reset=1:skip=0:limit=100
        siti=print_summary=1
        format=gray,showinfo
        format=pal8,showinfo
        idet
        freezedetect=n=1:d=0.1
        blackdetect=d=0:pic_th=0.1:pix_th=0.9
        blackframe=0:255
        thumbnail=4
        split,psnr
        split,ssim
        split,vif
        split,msad
        split,identity
        split,corr
        split,xpsnr
        split,ssim360
        vmafmotion
        bbox
        detelecine,hflip
        separatefields,showinfo
        telecine=pattern=2332:first_field=bottom
        format=gray10,showinfo
        split[a][b];[b]boxblur[c];[a][c]ssim360=ref_projection=equirect:use_tape=1
        split[a][b];[b]boxblur=1:1[c];[a][c]ssim360
        mestimate,cropdetect=mode=mvedges
        mestimate=method=esa,cropdetect=mode=mvedges:skip=0:mv_threshold=1
        split[a][b];[b]boxblur[c];[a][c]psnr
        split[a][b];[b]boxblur[c];[a][c]ssim
        split[a][b];[b]boxblur[c];[a][c]vif
        split[a][b];[b]boxblur[c];[a][c]msad
        split[a][b];[b]boxblur[c];[a][c]identity
        split[a][b];[b]boxblur[c];[a][c]corr
        split[a][b];[b]boxblur[c];[a][c]xpsnr
        format=gbrp10,split[a][b];[b]negate[c];[a][c]psnr
        format=gbrp,split[a][b];[b]negate[c];[a][c]ssim
        colordetect=mode=color_range
        idet=analyze_interlaced_flag=1
        interlace,idet
        """;

    internal const string LogList = """
        volumedetect
        silencedetect=n=0.3:d=0.0005
        silencedetect=n=-20dB:d=0.001:m=1
        aformat=fltp,silencedetect=n=0.3:d=0.002:m=1
        aformat=s32p,silencedetect=n=0.3:d=0.0005
        astats
        astats=length=1
        aformat=s16p,astats=length=0.01:reset=3
        aformat=s64,astats
        aformat=fltp,astats=measure_overall=Peak_level+RMS_level+DC_offset:measure_perchannel=none
        aformat=dbl,astats=measure_perchannel=Min_level+Max_level:measure_overall=Peak_level
        aformat=dblp,astats=metadata=1,ametadata=print
        loudnorm=print_format=json
        loudnorm=print_format=summary:dual_mono=1
        lowpass=f=0
        chorus=1:1:50|60:0.4|0.32:0.25|0.4:2|2.3
        aecho=0.9:0.9:10:0.9
        compand=attacks=0|0|0|0|0|0|0|0|0:decays=0.8|0.8|0.8|0.8|0.8|0.8|0.8|0.8|0.8
        asettb=1/100,asetrate=8000
        asplit[a][b];[a][b]join=channel_layout=mono
        ebur128
        ebur128=peak=sample+true:framelog=info:dualmono=1
        ebur128=peak=true:scale=relative:target=-18:framelog=quiet
        ebur128=metadata=1:peak=sample+true:framelog=info
        replaygain
        drmeter
        aformat=flt,drmeter=0.05
        drmeter=0.02
        asplit[a][b];[b]lowpass=1000[c];[a][c]asdr
        asplit[a][b];[b]lowpass=1000[c];[a][c]asisdr
        asplit[a][b];[b]lowpass=1000[c];[a][c]apsnr=enable=gt(t\,0.1)
        asplit[a][b];[a][b]apsnr
        adeclick
        adeclip
        anull,ametadata=add:key=foo:value=bar,ametadata=print
        astats=metadata=1:reset=1,ametadata=print
        astats=metadata=1,ametadata=select:key=lavfi.astats.Overall.Peak_level:value=-10:function=less,ametadata=print:key=lavfi.astats.Overall.Peak_level
        ametadata=add:key=a:value=10,ametadata=add:key=b:value=2,ametadata=add:key=c:value=3,ametadata=modify:key=a:value=7,ametadata=print,ametadata=delete:key=c:value=3.0:function=equal,ametadata=print,ametadata=delete,ametadata=print
        ametadata=add:key=a:value=abcdef,ametadata=print:key=a:value=abc:function=starts_with,ametadata=print:key=a:value=def:function=ends_with,ametadata=print:key=a:value=def,ametadata=print:file=-:enable=0
        ametadata=add:key=a:value=10:enable='lt(n,3)',ametadata=print:key=a:value=3:function=expr:expr='gt(VALUE1,VALUE2*2)'
        ashowinfo
        asetnsamples=1000:p=0,ashowinfo
        """;
}
