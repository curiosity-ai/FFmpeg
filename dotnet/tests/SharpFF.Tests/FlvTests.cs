using SharpFF.Codec;
using SharpFF.Format;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>FLV and IVF demuxers and muxers.</summary>
public class FlvTests
{
    private const string Source = "-f lavfi -i testsrc2=s=320x240:r=25:d=2 -f lavfi -i sine=440:r=44100:d=2 ";
    private const string CopyCrc = "-map 0 -c copy -f framecrc";

    [Theory]
    [InlineData("Enigma_Principles_of_Lust-part.flv")]
    [InlineData("concat.flv")]
    [InlineData("streamloop.flv")]
    public void FateDemux(string name) => AssertSame(Reference.Fate("flv/" + name), CopyCrc);

    [Theory]
    [InlineData("nellymoser/nellymoser.flv")]
    [InlineData("nellymoser/nellymoser-discont.flv")]
    public void FateAudio(string name) => AssertSame(Reference.Fate(name), CopyCrc);

    [Theory]
    [InlineData("swf.flv", "-c:v flv -b:v 400k -c:a adpcm_swf", "")]
    [InlineData("index.flv", "-c:v flv -g 10 -c:a aac -flvflags add_keyframe_index", "-flvflags add_keyframe_index")]
    [InlineData("pcm.flv", "-c:v flv -c:a pcm_s16le -flvflags no_duration_filesize", "-flvflags no_duration_filesize")]
    [InlineData("audio.flv", "-map 1:a -c:a pcm_u8", "-flvflags no_metadata+no_sequence_end")]
    [InlineData("surround.flv", "-c:v flv -c:a aac -ac 6", "")]
    public void RoundTrip(string name, string args, string muxArgs)
    {
        string path = Media("flv-" + name, Source + args);
        AssertSame(path, CopyCrc);
        AssertSame(path, $"-map 0 -c copy {muxArgs} -f flv");
    }

    [Theory]
    [InlineData("x264.flv", "-c:v libx264 -c:a libmp3lame")]
    [InlineData("x264.ts", "-c:v libx264 -c:a aac")]
    [InlineData("x264.mp4", "-c:v libx264 -c:a aac")]
    public void H264(string name, string args)
    {
        string path = Media("flv-" + name, Source + args, systemFFmpeg: true);
        AssertSame(path, "-c copy -f flv");
        if (name == "x264.flv") AssertSame(path, CopyCrc);
    }

    [Fact]
    public void RawStreams()
    {
        AssertSame(Reference.Fate("h264/extreme-plane-pred.h264"), "-c copy -f flv");
        AssertSame(Reference.Fate("vvc-conformance/APSALF_A_2.bit"), "-c copy -bsf setts=pts=N:dts=N -f flv");
        AssertSame(Reference.Fate("vvc-conformance/HRD_A_3.bit"), "-c copy -bsf setts=pts=N:dts=N -f flv");
        AssertSame(Media("flv-vvc.flv", $"-i {Reference.Fate("vvc-conformance/APSALF_A_2.bit")} -c copy -bsf setts=pts=N:dts=N"), CopyCrc);
        AssertSame(Media("flv-adts.aac", "-f lavfi -i sine=440:r=44100:d=2 -c:a aac"), "-c copy -f flv");
    }

    [Fact]
    public void Seek()
    {
        string path = Media("flv-index.flv", Source + "-c:v flv -g 10 -c:a aac -flvflags add_keyframe_index");
        using var d = FormatRegistry.Open(path);
        using var pkt = new Packet();
        Assert.True(d.SeekFile(-1, long.MinValue, 1_300_000, 1_300_000, SeekFlags.None));
        Assert.True(d.ReadFrame(pkt));
        Assert.Equal(1223, pkt.Dts); // first packet of ffprobe -read_intervals 1.3
    }

    [Fact]
    public void Damaged()
    {
        DemuxFuzz.Run(Media("flv-index.flv", Source + "-c:v flv -g 10 -c:a aac -flvflags add_keyframe_index"));
        DemuxFuzz.Run(Reference.Fate("flv/multitrack.flv"), 25);
    }

    [Theory]
    [InlineData("vp8.ivf", "libvpx")]
    [InlineData("vp9.ivf", "libvpx-vp9 -cpu-used 5")]
    public void Ivf(string name, string encoder)
    {
        string path = Media("ivf-" + name, Source + "-an -c:v " + encoder, systemFFmpeg: true);
        DemuxFuzz.Run(path, 20);
        Assert.SkipWhen(ParserRegistry.Create(name[..3] == "vp8" ? CodecId.Vp8 : CodecId.Vp9) is null, "key frames are found by the VP8/VP9 parsers, which are not registered");
        AssertSame(path, CopyCrc);
        AssertSame(path, "-c copy -f ivf");
    }
}
