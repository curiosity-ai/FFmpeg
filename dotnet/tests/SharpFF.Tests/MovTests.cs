namespace SharpFF.Tests;

public class MovTests
{
    /// <summary>Seeks to recovery points: intra refresh in H.264, gradual decoder refresh in VVC.</summary>
    [Theory]
    [InlineData("h264/intra_refresh.h264", "")]
    [InlineData("h264/intra_refresh.h264", " -movflags frag_keyframe+empty_moov")]
    [InlineData("vvc-conformance/GDR_B_2.bit", "")]
    public void RecoverySeek(string sample, string options)
    {
        string f = Path.Combine(Path.GetTempPath(), $"recovery-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(f, Reference.Ref(Reference.Fate(sample), "-map 0:v -c copy" + options + " -f mp4"));
            foreach (string at in new[] { "0.3", "0.7", "1.1", "2.5", "4.5", "6" })
                Reference.AssertSame(f, "-c copy -frames:v 4 -f framecrc", "-seek_flags preroll -ss " + at);
            ProbeCompare.Same("-seek_flags", "preroll", "-read_intervals", "0.7%+#4", "-show_packets", f);
        }
        finally { File.Delete(f); }
    }

    private const string Copy = "-map 0 -c copy -f framecrc";
    private const string V = "-f lavfi -i testsrc2=s=176x144:r=25:d=2", A = "-f lavfi -i sine=440:r=44100:d=2";

    [Theory]
    [InlineData("alac", "")] [InlineData("pcm_s16le", "")] [InlineData("pcm_s24be", "")] [InlineData("pcm_f64be", "")] [InlineData("pcm_u8", "")]
    [InlineData("pcm_mulaw", "")] [InlineData("adpcm_ima_qt", "")] [InlineData("adpcm_ms", "")] [InlineData("ac3", "")]
    public void AudioInMov(string codec, string extra) => Reference.AssertSame(Reference.Media($"mov-a-{codec}.mov", $"{A} -ac 2 -c:a {codec} {extra}"), Copy);

    [Theory]
    [InlineData("alac")] [InlineData("flac")] [InlineData("ac3")] [InlineData("eac3")] [InlineData("mp2")] [InlineData("pcm_s16le")]
    public void AudioInMp4(string codec) => Reference.AssertSame(Reference.Media($"mov-a-{codec}.mp4", $"{A} -c:a {codec}"), Copy);

    [Theory]
    [InlineData("mpeg2video", "")] [InlineData("mjpeg", "")] [InlineData("png", "")] [InlineData("prores_ks", "")] [InlineData("ffv1", "")]
    [InlineData("qtrle", "-pix_fmt pal8")] [InlineData("v210", "")] [InlineData("dvvideo", "-s 720x576 -pix_fmt yuv420p")] [InlineData("smc", "")]
    public void VideoInMov(string codec, string extra) =>
        Reference.AssertSame(Reference.Media($"mov-v-{codec}.mov", $"-f lavfi -i testsrc2=s=176x144:r=25:d=0.6 -c:v {codec} {extra}"), Copy);

    public static TheoryData<string, string> X264 => new()
    {
        { "x264aac.mp4", "-g 12 -c:a aac" }, { "x264mp3.mov", "-bf 3 -c:a libmp3lame" }, { "x264opus.mp4", "-g 12 -c:a libopus" },
        { "x264frag.mp4", "-g 10 -c:a aac -movflags frag_keyframe+empty_moov" },
        { "x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash" },
        { "x264nego.mp4", "-g 10 -c:a aac -movflags negative_cts_offsets+faststart" },
    };

    private static string X264File(string name, string args) => Reference.Media("mov-" + name, $"{V} {A} -c:v libx264 -preset fast {args}", systemFFmpeg: true);

    [Theory, MemberData(nameof(X264))]
    public void H264(string name, string args) => Reference.AssertSame(X264File(name, args), Copy);

    [Theory]
    [InlineData("x264mp3.mov", "-bf 3 -c:a libmp3lame")]
    [InlineData("x264opus.mp4", "-g 12 -c:a libopus")]
    [InlineData("x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash")]
    public void ProbeAndSeek(string name, string args)
    {
        string f = X264File(name, args);
        ProbeCompare.AssertStreams(f);
        foreach (string t in new[] { "0", "0.33", "1.1", "1.7" }) ProbeCompare.AssertPackets(f, t + "%+#8");
    }

    [Theory]
    [InlineData("mov/mov-1elist-1ctts.mov")] [InlineData("mov/mov-3elist.mov")] [InlineData("mov/mov-3elist-1ctts.mov")] [InlineData("mov/mov-1elist-noctts.mov")]
    [InlineData("mov/mov-elist-starts-ctts-2ndsample.mov")] [InlineData("mov/mov-1elist-ends-last-bframe.mov")] [InlineData("mov/mov-2elist-elist1-ends-bframe.mov")]
    [InlineData("mov/mov_ibi_elst_starts_b.mov")] [InlineData("mov/elst_ends_betn_b_and_i.mp4")] [InlineData("mov/frag_overlap.mp4")]
    [InlineData("mov/mov_neg_first_pts_discard.mov")] [InlineData("mov/mov_neg_first_pts_discard_vorbis.mp4")] [InlineData("mov/displaymatrix.mov")]
    [InlineData("mov/white_zombie_scrunch-part.mov")] [InlineData("mov/mp4-init-nonkeyframe.mp4")] [InlineData("mov/vfr-7-12-1-sequence.mp4")]
    [InlineData("mov/fcp_export8-236.mov")] [InlineData("mov/faststart-4gb-overflow.mov")] [InlineData("mov/mpegh_layout16.mp4")]
    [InlineData("h264/thezerotheorem-cut.mp4")] [InlineData("h264/wwwq_cut.mp4")] [InlineData("h264/extradata-reload-multi-stsd.mov")]
    public void FateSamples(string file)
    {
        string f = Reference.Fate(file);
        Reference.AssertSame(f, Copy);
    }

    [Theory]
    [InlineData("mov/mov-3elist.mov", "1.3")] [InlineData("mov/mov-2elist-elist1-ends-bframe.mov", "0.5")] [InlineData("mov/frag_overlap.mp4", "1")]
    [InlineData("mov/displaymatrix.mov", "0.7")] [InlineData("mov/fcp_export8-236.mov", "2")]
    public void FateSeek(string file, string time) => ProbeCompare.AssertPackets(Reference.Fate(file), time + "%+#10");

    [Fact]
    public void Damaged()
    {
        DemuxFuzz.Run(X264File("x264mp3.mov", "-bf 3 -c:a libmp3lame"), 40, "moov");
        DemuxFuzz.Run(X264File("x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash"), 40, "moov");
        DemuxFuzz.Run(Reference.Fate("mov/mov-3elist.mov"), 40, "moov");
    }
}
