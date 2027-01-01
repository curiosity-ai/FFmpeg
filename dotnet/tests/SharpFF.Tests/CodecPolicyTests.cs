using SharpFF.Codec;
using SharpFF;
using SharpFF.Format;

namespace SharpFF.Tests;

/// <summary>Blocking is for the whole process, so nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(CodecPolicyTests), DisableParallelization = true)]
public sealed class CodecPolicyCollection;

[Collection(nameof(CodecPolicyTests))]
public sealed class CodecPolicyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("policy").FullName;
    public void Dispose()
    {
        CodecPolicy.Clear();
        Directory.Delete(_dir, true);
    }

    private static string Clip => Reference.Media("policy-aac.mp4", "-f lavfi -i testsrc2=s=160x120:r=25:d=1 -f lavfi -i sine=d=1 -c:v mpeg4 -c:a aac");

    [Fact]
    public void NothingIsBlockedByDefault()
    {
        Assert.Empty(CodecBlocklist.Blocked);
        Assert.True(Media.Probe(Clip).Audio!.CanDecode);
        Media.From(Clip).ToNothing().Run();
    }

    [Fact]
    public void BlockedCodecsAreNeitherDecodedNorEncoded()
    {
        string wav = Path.Combine(_dir, "a.wav");
        Media.ExtractAudio(Clip, wav).Run();
        CodecBlocklist.Block();
        Assert.Equal(CodecBlocklist.Codecs.Order(StringComparer.Ordinal), CodecBlocklist.Blocked);
        Assert.Equal(MediaError.CodecBlocked, Assert.Throws<MediaException>(() => Media.From(Clip).ToNothing().Run()).Error);
        Assert.Equal(MediaError.CodecBlocked, Assert.Throws<MediaException>(() => Media.From(wav).To(Path.Combine(_dir, "b.m4a")).Run()).Error);
        Assert.Equal(MediaError.CodecBlocked, Assert.Throws<MediaException>(() => Media.From(Clip).ToSamples(static _ => { }).Run()).Error);
    }

    [Fact]
    public void ProbingAndCopyingStillWork()
    {
        string open = Path.Combine(_dir, "open.mkv"), blocked = Path.Combine(_dir, "blocked.mkv");
        Media.Remux(Clip, open).Run();
        CodecBlocklist.Block("aac");
        var info = Media.Probe(Clip);
        Assert.Equal(("aac", 44100, false), (info.Audio!.Codec, info.Audio.SampleRate, info.Audio.CanDecode));
        Assert.True(info.Video!.CanDecode);
        Media.Remux(Clip, blocked).Run();
        Assert.Equal(File.ReadAllBytes(open).Length, File.ReadAllBytes(blocked).Length);
        Media.From(Clip).ToNothing(static o => o.NoAudio()).Run();
    }

    /// <summary>Without the decoder the parameters come from the headers alone; the delay and its order of output are those of the decoder.</summary>
    [Theory]
    [InlineData("h264-conformance/FM1_BT_B.h264")]
    [InlineData("h264-conformance/MR4_TANDBERG_C.264")]
    [InlineData("h264-conformance/MR5_TANDBERG_C.264")]
    [InlineData("h264-conformance/CVSE3_Sony_H.jsv")]
    [InlineData("h264-conformance/CVMP_MOT_FLD_L30_B.26l")]
    [InlineData("h264/interlaced_crop.mp4")]
    [InlineData("hevc-conformance/RAP_A_docomo_4.bit")]
    public void HeadersGiveTheParameters(string sample)
    {
        CodecBlocklist.Block();
        ProbeCompare.Same("-show_entries", "stream=codec_name,profile,level,width,height,has_b_frames,sample_aspect_ratio,pix_fmt,color_range,color_space,chroma_location,field_order," +
            "refs,r_frame_rate,avg_frame_rate,duration,bit_rate,bits_per_raw_sample:packet=pts,dts,duration,size,flags", Reference.Fate(sample));
    }

    /// <summary>No decoder or encoder can be opened past the policy, whatever its name is.</summary>
    [Fact]
    public void EveryImplementationObeys()
    {
        CodecBlocklist.Block();
        int n = 0;
        foreach (var d in CodecRegistry.Decoders.Where(static d => CodecPolicy.Listed.Contains(d.Id)))
        {
            Assert.Equal(Util.ErrorCode.CodecBlocked, Assert.Throws<Util.SharpFFException>(() => d.Create(new() { CodecId = d.Id }, [])).Code);
            n++;
        }
        foreach (var e in CodecRegistry.Encoders.Where(static e => CodecPolicy.Listed.Contains(e.Id)))
        {
            Assert.Equal(Util.ErrorCode.CodecBlocked, Assert.Throws<Util.SharpFFException>(() => e.Create(new() { CodecId = e.Id }, new(1, 25), [])).Code);
            n++;
        }
        Assert.True(n >= 10, $"{n}");
        Assert.Throws<ArgumentException>(() => CodecBlocklist.Block("h2645"));
    }
}
