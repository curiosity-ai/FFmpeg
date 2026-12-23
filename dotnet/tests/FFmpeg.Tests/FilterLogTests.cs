using static FFmpeg.Tests.FilterTests;
using static FFmpeg.Tests.GraphCompare;

namespace FFmpeg.Tests;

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


    /// <summary>No file, no endless source and no damaged command time may do worse than an <see cref="Util.FFmpegException"/>.</summary>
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
